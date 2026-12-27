#!/usr/bin/env python3
"""Fetch and validate the NuGet packages produced by the successful Synqra Azure build."""
import argparse
import io
import json
import os
import re
import tarfile
import time
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path
from xml.etree import ElementTree

AZURE = "https://dev.azure.com/xkit/Synqra/_apis/build"
DEFINITION = 103
REPOSITORY = "gusarov/Synqra"
BRANCH = "refs/heads/main"
LIMIT = 128 * 1024 * 1024
ACCESS_TOKEN = None


class SafeRedirect(urllib.request.HTTPRedirectHandler):
    """Keep the ADO bearer token on approved Azure DevOps origins only."""
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        new = super().redirect_request(req, fp, code, msg, headers, newurl)
        if urllib.parse.urlsplit(req.full_url).netloc != urllib.parse.urlsplit(newurl).netloc:
            if new is not None:
                new.remove_header("Authorization")
        return new


def request(url, limit=LIMIT, accept="application/json"):
    headers = {"Accept": accept, "User-Agent": "Synqra-nuget-publisher"}
    if ACCESS_TOKEN:
        if not valid_download_url(url):
            raise ValueError("Refusing to send Azure token to an unexpected host")
        headers["Authorization"] = f"Bearer {ACCESS_TOKEN}"
    opener = urllib.request.build_opener(SafeRedirect())
    with opener.open(urllib.request.Request(url, headers=headers), timeout=60) as response:
        data = response.read(limit + 1)
    if len(data) > limit:
        raise ValueError("Response exceeds size limit")
    return data


def api(path, **params):
    params["api-version"] = "7.1"
    return json.loads(request(f"{AZURE}/{path}?{urllib.parse.urlencode(params)}"))


def check_build(build, sha):
    if (
        build["definition"]["id"] != DEFINITION
        or build["repository"]["id"].casefold() != REPOSITORY.casefold()
        or build["sourceBranch"] != BRANCH
        or build["sourceVersion"].casefold() != sha.casefold()
    ):
        raise ValueError("Build does not match the expected pipeline, repository, main branch and commit")
    if build["status"] != "completed" or build.get("result") != "succeeded":
        raise ValueError("Azure build did not succeed")
    return build


def find_build(sha, build_id, wait_seconds):
    if build_id is not None:
        return check_build(api(f"builds/{build_id}"), sha)
    deadline = time.monotonic() + wait_seconds
    while True:
        rows = api(
            "builds", definitions=DEFINITION, branchName=BRANCH,
            queryOrder="queueTimeDescending", **{"$top": 100}
        )["value"]
        matches = [b for b in rows if b["sourceVersion"].casefold() == sha.casefold()]
        successful = [b for b in matches if b["status"] == "completed" and b.get("result") == "succeeded"]
        if successful:
            return check_build(successful[0], sha)
        if matches and all(b["status"] == "completed" for b in matches):
            raise ValueError(f"Build(s) for {sha} did not succeed")
        if time.monotonic() >= deadline:
            raise TimeoutError(f"No successful Azure build for {sha} before timeout")
        print(f"Waiting for Azure build of {sha}...", flush=True)
        time.sleep(min(20, max(0, deadline - time.monotonic())))


def valid_download_url(url):
    parsed = urllib.parse.urlsplit(url)
    return parsed.scheme == "https" and (
        parsed.hostname == "dev.azure.com"
        or (parsed.hostname or "").endswith(".artifacts.visualstudio.com")
    )


def read_artifact(build):
    rows = api(f"builds/{build['id']}/artifacts")["value"]
    candidates = [v for v in rows if v["name"] == "Job1" and v["resource"]["type"] == "PipelineArtifact"]
    if len(candidates) != 1:
        raise ValueError("Expected exactly one Job1 pipeline artifact")
    url = candidates[0]["resource"]["downloadUrl"]
    if not valid_download_url(url):
        raise ValueError("Unexpected artifact download host")
    return request(url, accept="application/zip")


def verify_package(data):
    with zipfile.ZipFile(io.BytesIO(data)) as package:
        spec = [n for n in package.namelist() if n.lower().endswith(".nuspec") and "/" not in n]
        if len(spec) != 1:
            raise ValueError("Package has no unique root nuspec")
        if package.getinfo(spec[0]).file_size > 1024 * 1024:
            raise ValueError("Oversized nuspec")
        root = ElementTree.fromstring(package.read(spec[0]))
        metadata = root.find("{*}metadata")
        if metadata is None:
            raise ValueError("Invalid nuspec")
        package_id = metadata.findtext("{*}id") or ""
        version = metadata.findtext("{*}version") or ""
        if not re.fullmatch(r"Synqra(?:[.][A-Za-z0-9_-]+)*", package_id, re.IGNORECASE) or not version:
            raise ValueError(f"Unexpected package identity {package_id!r}")
        return package_id, version


def extract_packages(artifact, output):
    packages = {}
    identities = set()
    with zipfile.ZipFile(io.BytesIO(artifact)) as wrapper:
        names = [n for n in wrapper.namelist() if n in ("build.tar", "Job1/build.tar")]
        if len(names) != 1 or wrapper.getinfo(names[0]).file_size > LIMIT:
            raise ValueError("Expected exactly one bounded build.tar")
        with tarfile.open(fileobj=io.BytesIO(wrapper.read(names[0])), mode="r:*") as archive:
            total = 0
            for member in archive:
                name = member.name.removeprefix("./")
                if not name.lower().endswith(".nupkg") or name.lower().endswith(".symbols.nupkg"):
                    continue
                if not member.isfile() or not re.fullmatch(r"[A-Za-z0-9_.+-]+[.]nupkg", name, re.IGNORECASE):
                    raise ValueError("Unexpected package path or type in archive")
                total += member.size
                if total > LIMIT:
                    raise ValueError("Oversized package data")
                data = archive.extractfile(member).read()
                package_id, version = verify_package(data)
                identity = (package_id.casefold(), version.casefold())
                if identity in identities or name.casefold() in packages:
                    raise ValueError("Duplicate package identity or name")
                identities.add(identity)
                packages[name.casefold()] = (name, data, package_id, version)
    if not packages:
        raise ValueError("No NuGet packages found")
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ValueError("Output directory must be empty")
    for name, data, package_id, version in packages.values():
        (output / name).write_bytes(data)
        print(f"Validated {package_id} {version}")
    print(f"Prepared {len(packages)} packages")


def main():
    global ACCESS_TOKEN
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sha", required=True, help="Expected 40-character main commit SHA")
    parser.add_argument("--build-id", type=int, help="Optional exact Azure run ID (same commit)")
    parser.add_argument("--wait-seconds", type=int, default=1200)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--allow-unauthenticated-test", action="store_true", help="Local test only; never use for CI")
    args = parser.parse_args()
    if not re.fullmatch("[0-9a-fA-F]{40}", args.sha) or args.wait_seconds < 0:
        parser.error("Invalid SHA or wait duration")
    ACCESS_TOKEN = os.environ.get("ADO_ACCESS_TOKEN")
    if not ACCESS_TOKEN and not args.allow_unauthenticated_test:
        parser.error("ADO_ACCESS_TOKEN is required; no anonymous production fallback")
    build = find_build(args.sha, args.build_id, args.wait_seconds)
    print(f"Using successful Azure build {build['id']} ({build['buildNumber']})")
    extract_packages(read_artifact(build), args.output)


if __name__ == "__main__":
    main()
