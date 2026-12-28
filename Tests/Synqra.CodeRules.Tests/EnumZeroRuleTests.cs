using System.Reflection;

namespace Synqra.CodeRules.Tests;

// Owner rule (AGENTS.md "Code rules as tests"): an enum never gives 0 a real meaning.
public class EnumZeroRuleTests
{
	// A 0 member must say "no value": one of these names, or a name starting with "Unknown" (UnknownOutsideOfNUnit).
	readonly string[] _noValueNames = ["None", "Unknown", "Unspecified", "Undefined", "Invalid"];

	// Enums that broke the rule before it was a test. Do not renumber them (values may be stored or sent).
	// This list only shrinks: the test fails when an entry is gone or passes, and no new entry may be added.
	// An entry is "<project>: <full type name>".
	readonly HashSet<string> _existingViolations =
	[
		"Synqra.AppendStorage.MongoDb: Synqra.AppendStorage.MongoDb.SynqraUpgradeScope",
		"Synqra.BinarySerializer: Synqra.BinarySerializer.SbxSerializer.ListItemTypeId",
		"Synqra.BinarySerializer: Synqra.BinarySerializer.SbxSerializer.ListTypeId",
		"Synqra.BlobStorage.Abstractions: Synqra.BlobStorage.TailAppendResult",
	];

	string RepositoryRoot => typeof(EnumZeroRuleTests).Assembly
		.GetCustomAttributes<AssemblyMetadataAttribute>()
		.Single(attribute => attribute.Key == "RepositoryRoot")
		.Value!
		;

	[Test]
	public async Task EveryEnumKeepsZeroInvalid()
	{
		var enums = new EnumScanner(RepositoryRoot).ScanEnums();
		var problems = DescribeViolations(enums)
			.Concat(DescribeMirrorCommentProblems(enums))
			.Concat(DescribeStaleEntries(enums, _existingViolations, "existing violations"))
			.ToList()
			;
		Console.WriteLine($"Scanned {enums.Count} enums; {enums.Count(IsViolation)} give 0 a meaning, {enums.Count(IsWindowsMirror)} mirror a Windows API type, {_existingViolations.Count} older violations listed.");
		await Assert.That(problems).IsEmpty().Because(Environment.NewLine + string.Join(Environment.NewLine, problems));
	}

	bool IsNoValueName(string name)
		=> _noValueNames.Contains(name) || name.StartsWith("Unknown", StringComparison.Ordinal);

	// An enum that copies a Windows API type keeps that API's numbers, only with the mirror comment right above it,
	// and only in a project that calls the Windows API (has a DllImport or LibraryImport).
	bool IsWindowsMirror(ScannedEnum scanned)
		=> scanned.MirrorComment is not null && scanned.ProjectImportsNativeApi;

	bool IsViolation(ScannedEnum scanned)
		=> !IsWindowsMirror(scanned)
			&& (scanned.ZeroMember is { } zero
				? !IsNoValueName(zero)
				: scanned.HasUnresolvedValue);

	IEnumerable<string> DescribeViolations(IReadOnlyList<ScannedEnum> enums)
		=> enums
			.Where(IsViolation)
			.Where(scanned => !_existingViolations.Contains(scanned.Key))
			.Select(DescribeViolation)
			;

	string DescribeViolation(ScannedEnum scanned)
	{
		var cause = scanned.ZeroMember is { } zero
			? $"member '{zero}' is 0, so an unset value reads as '{zero}'"
			: "a member value cannot be computed from the source, so the scan cannot prove 0 is unused";
		return $"Enum {scanned.Key} ({scanned.File}:{scanned.Line}): {cause}. "
			+ "Fix: start the members from 1 (give the first member '= 1'), "
			+ "or add 'None = 0' (or 'Unknown = 0') as the first member. "
			+ "Only an enum that copies a Windows API type keeps a meaningful 0, and only with this comment right above it: "
			+ "'// Mirrors Win32 <API type>; 0 is <API constant>.'";
	}

	// A mirror comment in another wording, or in a project that calls no Windows API, exempts nothing: it fails.
	IEnumerable<string> DescribeMirrorCommentProblems(IReadOnlyList<ScannedEnum> enums)
		=> enums
			.Where(scanned => scanned.MalformedMirrorComment is not null)
			.Select(scanned => $"Enum {scanned.Key} ({scanned.File}:{scanned.Line}): the comment '{scanned.MalformedMirrorComment}' is not the mirror wording. "
				+ "Write exactly '// Mirrors Win32 <API type>; 0 is <API constant>.' with the Windows SDK names, "
				+ "for example '// Mirrors Win32 MONITOR_DPI_TYPE; 0 is MDT_EFFECTIVE_DPI.', or reword the comment if the enum copies no Windows API type.")
			.Concat(enums
				.Where(scanned => scanned.MirrorComment is not null && !scanned.ProjectImportsNativeApi)
				.Select(scanned => $"Enum {scanned.Key} ({scanned.File}:{scanned.Line}): it carries a Windows API mirror comment, "
					+ $"but project {scanned.Project} has no DllImport or LibraryImport, so nothing passes the enum to Windows. Remove the comment and keep 0 invalid."))
			;

	// A listed enum that is gone or passes now must leave the list.
	IEnumerable<string> DescribeStaleEntries(IReadOnlyList<ScannedEnum> enums, HashSet<string> listed, string listName)
		=> listed
			.Where(key => !enums.Any(scanned => scanned.Key == key && IsViolation(scanned)))
			.Select(key => enums.Any(scanned => scanned.Key == key)
				? $"Enum {key} keeps 0 invalid now: remove it from the {listName} list in {nameof(EnumZeroRuleTests)}."
				: $"Enum {key} is gone: remove it from the {listName} list in {nameof(EnumZeroRuleTests)}.")
			;
}
