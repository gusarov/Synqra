using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Contoso.Playwright;

/// <summary>
/// The warm-load benchmark: a browser whose log holds a stream's snapshot and then a long tail of updates, as a Quotaly browser does
/// days after its last empty start (prod 2026-12-21: 1,082 objects in the snapshot, 109,785 events after it, store ready at ~19 s).
/// The scene, the tail and the reloads are sized by SYNQRA_BENCH_NODES (2000), SYNQRA_BENCH_EDITS (100000) and SYNQRA_BENCH_RELOADS (3).
/// Each reload prints the store-ready time (page start to the projection served) and the stage trace's split of it: IndexedDB wait,
/// deserialization and apply for the projection's fold, and the replication service's own read of the log on connect.
/// </summary>
[TestFixture]
[Explicit("a benchmark: minutes of setup, and its bar is the measurement it prints")]
[Category("Benchmark")]
[NonParallelizable]
public class WarmLoadBenchmarkTests : BrowserTest
{
	readonly HttpClient _server = new() { BaseAddress = new Uri(Environment.GetEnvironmentVariable("SYNQRA_CONTOSO_TEST_HOST") is { Length: > 0 } host ? host : "http://localhost:5063/"), Timeout = TimeSpan.FromMinutes(30), };

	int Nodes => ReadSetting("SYNQRA_BENCH_NODES", 2000);

	int Edits => ReadSetting("SYNQRA_BENCH_EDITS", 100_000);

	int Reloads => ReadSetting("SYNQRA_BENCH_RELOADS", 3);

	[TearDown]
	public void Close() => _server.Dispose();

	[Test]
	public async Task A_warm_load_behind_a_long_tail_is_ready_in_under_a_second()
	{
		var stream = Guid.NewGuid();
		using (var response = await _server.PostAsJsonAsync($"api/streams/{stream:D}/scene", new { prefix = "bench", nodes = Nodes }))
		{
			response.EnsureSuccessStatusCode();
		}
		var page = await (await NewContext()).NewPageAsync();
		var stages = new List<string>();
		page.Console += (_, message) =>
		{
			lock (stages)
			{
				stages.Add(message.Text);
			}
		};
		await OpenAsync(page, stream);
		await Expect(page.GetByTestId("caught-up")).ToHaveTextAsync("caught up", new() { Timeout = 120_000, });
		TestContext.Out.WriteLine($"cold: snapshots {await page.GetByTestId("snapshots").InnerTextAsync()}, nodes {await page.GetByTestId("node-count").InnerTextAsync()}");

		await page.GotoAsync("about:blank"); // away while the master writes the tail
		using (var response = await _server.PostAsJsonAsync($"api/streams/{stream:D}/scene/churn", new { edits = Edits, batchSize = 500, }))
		{
			response.EnsureSuccessStatusCode();
		}
		await OpenAsync(page, stream);
		await Expect(page.GetByTestId("caught-up")).ToHaveTextAsync("caught up", new() { Timeout = 1_200_000, });
		TestContext.Out.WriteLine($"tail stored: {await page.GetByTestId("frames").InnerTextAsync()} frames");

		var readies = new List<double>();
		for (var i = 0; i < Reloads; i++)
		{
			lock (stages)
			{
				stages.Clear();
			}
			await page.ReloadAsync();
			await Expect(page.GetByTestId("ready")).ToBeVisibleAsync(new() { Timeout = 300_000, });
			await Expect(page.GetByTestId("caught-up")).ToHaveTextAsync("caught up", new() { Timeout = 300_000, });
			await Task.Delay(2_000); // the replication service's own read of the log ends after the page is ready
			var started = double.Parse(await page.GetByTestId("started-ms").InnerTextAsync(), CultureInfo.InvariantCulture);
			var ready = double.Parse(await page.GetByTestId("ready-ms").InnerTextAsync(), CultureInfo.InvariantCulture);
			readies.Add(ready - started);
			TestContext.Out.WriteLine($"warm load {i + 1}: store ready in {ready - started:F0} ms (page started {started:F0} ms after navigation)");
			lock (stages)
			{
				foreach (var line in stages.Where(IsSplit))
				{
					TestContext.Out.WriteLine($"  {line}");
				}
				File.WriteAllLines(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"warm-load-{i + 1}.console.txt"), stages);
			}
		}
		var median = readies.Order().ElementAt(readies.Count / 2);
		TestContext.Out.WriteLine($"warm load median: {median:F0} ms over {readies.Count} reloads ({Nodes} nodes, {Edits} edits after the snapshot)");
		Assert.That(median, Is.LessThan(1_000), "store ready on a warm load, whatever the history");
	}

	async Task OpenAsync(IPage page, Guid stream)
	{
		await page.GotoAsync(new Uri(_server.BaseAddress!, $"scene?stream={stream:D}&quiet=true&trace=1&keep=1").ToString());
		await Expect(page.GetByTestId("ready")).ToBeVisibleAsync(new() { Timeout = 300_000, });
	}

	bool IsSplit(string line) => Regex.IsMatch(line, @"indexeddb .*waited|catch-up done|append storage .*deserialized|snapshot at .* applied|replication: (connected|caught up)");

	int ReadSetting(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;
}
