using System.Net.Http.Json;
using Microsoft.Playwright;

namespace Contoso.Playwright;

/// <summary>
/// One tab clears the database the tabs share while it alone holds it: the IndexedDB package's script over the browser's own Web
/// Locks, BroadcastChannel and IndexedDB, each tab a page of one browser context.
/// </summary>
[TestFixture]
[Category("LocalLog")]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class LocalLogHandoverBrowserTests : BrowserTest
{
	readonly Uri _server = new(Environment.GetEnvironmentVariable("SYNQRA_CONTOSO_TEST_HOST") is { Length: > 0 } host ? host : "http://localhost:5063/");

	[Test]
	public async Task Should_clear_once_an_idle_tab_let_go_and_refuse_what_that_tab_writes_after()
	{
		var (first, second) = await OpenTwoTabsAsync();

		await first.EvaluateAsync("async () => { window.handle = await tab.script.acquireAlone(tab.db, 'blobs', 3000); }");
		Assert.That(await first.EvaluateAsync<string?>("() => window.handle"), Is.Not.Null, "the idle tab let go");
		await second.EvaluateAsync("() => { window.late = tab.add('late').then(() => 'stored', e => e.message); window.settled = false; window.late.then(() => window.settled = true); }");
		Assert.That(await first.EvaluateAsync<bool>("() => tab.script.clearAlone(tab.db, 'blobs', 'log', window.handle)"), Is.True);
		await first.EvaluateAsync("() => tab.add('snapshot')");
		await Task.Delay(200);
		Assert.That(await second.EvaluateAsync<bool>("() => window.settled"), Is.False, "the other tab's write waits while the clearing tab holds the lock");

		await first.EvaluateAsync("() => tab.script.releaseAlone(tab.db, window.handle)");

		Assert.That(await second.EvaluateAsync<string>("() => window.late"), Does.Contain("another page cleared this local log"));
		await second.WaitForFunctionAsync("() => tab.told.length === 1");
		Assert.That(await second.EvaluateAsync<bool>("() => tab.told[0]"), Is.True, "its storage hears that the database was cleared");
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "snapshot" }));
		await first.EvaluateAsync("() => tab.add('after')");
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "after", "snapshot" }));
	}

	[Test]
	public async Task Should_give_up_at_once_while_the_other_tab_is_in_use()
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.Keyboard.PressAsync("a");

		await ExpectKeptAsync(first, second);
	}

	[Test]
	public async Task Should_give_up_when_the_other_tabs_storage_declines()
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.EvaluateAsync("() => { tab.declines = true; }");

		await ExpectKeptAsync(first, second);
	}

	/// <summary>A frozen page answers nothing, so it lets go when it freezes, and learns on resuming that the database was cleared.</summary>
	[Test]
	public async Task Should_not_wait_for_a_frozen_tab_and_tell_it_once_it_resumes()
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.EvaluateAsync("() => { tab.declines = true; document.dispatchEvent(new Event('freeze')); }"); // it would decline, were it asked
		await second.EvaluateAsync("() => { window.late = tab.add('late').then(() => 'stored', e => e.message); }");

		Assert.That(await first.EvaluateAsync<bool>("async () => { const handle = await tab.script.acquireAlone(tab.db, 'blobs', 3000); const cleared = await tab.script.clearAlone(tab.db, 'blobs', 'log', handle); tab.script.releaseAlone(tab.db, handle); return cleared; }"), Is.True);
		await second.EvaluateAsync("() => document.dispatchEvent(new Event('resume'))");

		Assert.That(await second.EvaluateAsync<string>("() => window.late"), Does.Contain("another page cleared this local log"));
		await second.WaitForFunctionAsync("() => tab.told.length === 1 && tab.told[0]");
		Assert.That(await ReadKeysAsync(first), Is.Empty);
	}

	/// <summary>The browser drops a closed page's locks, so nobody waits for it: the next tab finds the emptied log and goes on.</summary>
	[Test]
	public async Task Should_block_nobody_when_the_clearing_tab_dies_after_its_clear()
	{
		var (first, second) = await OpenTwoTabsAsync();
		Assert.That(await first.EvaluateAsync<bool>("async () => { const handle = await tab.script.acquireAlone(tab.db, 'blobs', 3000); return await tab.script.clearAlone(tab.db, 'blobs', 'log', handle); }"), Is.True);

		await first.CloseAsync();

		await second.WaitForFunctionAsync("() => tab.told.length === 1");
		Assert.That(await second.EvaluateAsync<bool>("() => tab.told[0]"), Is.True);
		await second.ReloadAsync();
		await LoadScriptAsync(second);
		await second.EvaluateAsync("() => tab.add('new')");
		Assert.That(await ReadKeysAsync(second), Is.EqualTo(new[] { "new" }));
	}

	/// <summary>A browser without Web Locks (an insecure origin): a page that was frozen writes on once it is back, as it did before there were locks.</summary>
	[Test]
	public async Task Should_write_after_a_freeze_in_a_browser_without_locks()
	{
		var page = await (await NewContext()).NewPageAsync();
		await page.AddInitScriptAsync("Object.defineProperty(Navigator.prototype, 'locks', { get: () => undefined });");
		await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
		await LoadScriptAsync(page);
		await page.EvaluateAsync("() => tab.add('before')");

		await page.EvaluateAsync("() => { document.dispatchEvent(new Event('freeze')); window.late = tab.add('while away'); document.dispatchEvent(new Event('resume')); }");
		var written = await page.EvaluateAsync<string>("() => Promise.race([Promise.all([window.late, tab.add('after')]).then(() => 'stored'), new Promise(done => setTimeout(() => done('hangs'), 5000))])");

		Assert.That(written, Is.EqualTo("stored"));
		Assert.That(await ReadKeysAsync(page), Is.EqualTo(new[] { "after", "before", "while away" }));
	}

	/// <summary>A tab frozen while it still waits for the lock is not granted it: it would hold every clear up, and hold the lock twice once back.</summary>
	[Test]
	public async Task Should_drop_the_waiting_request_of_a_tab_that_freezes()
	{
		var (first, second) = await OpenTwoTabsAsync();
		var handle = await first.EvaluateAsync<string>("() => tab.script.acquireAlone(tab.db, 'blobs', 3000)"); // the second tab let go and waits to be back
		await second.EvaluateAsync("() => document.dispatchEvent(new Event('freeze'))");
		await first.EvaluateAsync("handle => tab.script.releaseAlone(tab.db, handle)", handle);

		Assert.That(await ClearAsync(first), Is.True, "the frozen tab holds nothing");
		await second.EvaluateAsync("() => document.dispatchEvent(new Event('resume'))");

		await second.WaitForFunctionAsync("() => tab.told.length > 0 && tab.told[0]");
		Assert.That(await ClearAsync(first), Is.True, "back, it lets go when asked");
		Assert.That(await CountLocksAsync(first), Is.EqualTo(2), "one for each tab");
	}

	/// <summary>Two tabs ask at the same moment: asked twice, it would let go twice and hold a lock nobody lets go of.</summary>
	[Test]
	public async Task Should_ask_a_tab_once_when_two_requests_come_at_the_same_time()
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.EvaluateAsync("() => { tab.answerDelay = 200; }");

		await first.EvaluateAsync("() => { const channel = new BroadcastChannel('synqra-open:' + tab.db); channel.postMessage({ kind: 'release-requested', id: 'one' }); channel.postMessage({ kind: 'release-requested', id: 'two' }); }");
		await second.WaitForFunctionAsync("() => tab.told.length > 0");
		await Task.Delay(300);

		Assert.That(await second.EvaluateAsync<int>("() => tab.asked"), Is.EqualTo(1));
		Assert.That(await second.EvaluateAsync<bool[]>("() => tab.told"), Is.EqualTo(new[] { false }));
		Assert.That(await CountLocksAsync(first), Is.EqualTo(2), "one for each tab");
		Assert.That(await ClearAsync(first), Is.True);
	}

	async Task<bool> ClearAsync(IPage page)
		=> await page.EvaluateAsync<bool>("async () => { const handle = await tab.script.acquireAlone(tab.db, 'blobs', 1500); const cleared = handle !== null && await tab.script.clearAlone(tab.db, 'blobs', 'log', handle); if (handle !== null) { tab.script.releaseAlone(tab.db, handle); } return cleared; }");

	/// <summary>The locks held once nobody waits for one any more.</summary>
	async Task<int> CountLocksAsync(IPage page)
	{
		await page.WaitForFunctionAsync("async () => (await navigator.locks.query()).pending.length === 0");
		return await page.EvaluateAsync<int>("async () => (await navigator.locks.query()).held.length");
	}

	/// <summary>The wipe of a log that cannot be listed asks nobody. The other tab's next write is refused all the same, in its own transaction.</summary>
	[TestCase(true)]
	[TestCase(false, Description = "the wiping tab's message never arrives")]
	public async Task Should_refuse_the_writes_of_a_tab_whose_log_was_wiped_without_asking(bool told)
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.EvaluateAsync("() => tab.add('mine')");
		if (!told)
		{
			await first.EvaluateAsync("() => { BroadcastChannel.prototype.postMessage = () => { }; }");
		}

		await first.EvaluateAsync("() => tab.script.clearStore(tab.db, 'blobs', 'log')");

		foreach (var write in new[] { "tab.add('late')", "tab.script.appendAtTail(tab.db, 'blobs', 'log', 'late', new Uint8Array([1]), null, 'tag', null, null)", "tab.script.appendBatchAtTail(tab.db, 'blobs', 'log', ['late'], [new Uint8Array([1])], [null], ['tag'], null, null)", })
		{
			Assert.That(await second.EvaluateAsync<string>($"() => {write}.then(() => 'stored', e => e.message)"), Does.Contain("another page cleared this local log"));
		}
		await second.WaitForFunctionAsync("() => tab.told.length === 1 && tab.told[0]");
		await first.EvaluateAsync("() => tab.add('after')");
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "after" }));
	}

	/// <summary>The app's own page: its storage and replication answer, not a stand-in, and an edit made after the clear is not stored.</summary>
	[Test]
	public async Task Should_let_go_of_the_log_in_the_app_and_store_nothing_after_the_clear()
	{
		using var server = new HttpClient { BaseAddress = _server };
		using var response = await server.PostAsync("api/streams", null);
		var stream = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<StreamCreated>())!.StreamId;
		var context = await NewContext();
		var app = await context.NewPageAsync();
		await app.GotoAsync(new Uri(_server, $"seeding?stream={stream:D}&build=2").ToString());
		await Expect(app.GetByTestId("welcome-count")).ToHaveTextAsync("1", new() { Timeout = 60_000 });
		var clearing = await context.NewPageAsync();
		await clearing.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
		await LoadScriptAsync(clearing);
		await clearing.EvaluateAsync("name => { tab.db = 'Synqra-' + name; tab.log = name; }", $"Events-{stream:N}");

		Assert.That(await clearing.EvaluateAsync<string[]>("async () => Array.from(await tab.script.getKeys(tab.db, 'blobs', tab.log, null, false, 100))"), Is.Not.Empty, "the app's log is the one looked at");

		// Until its first events are acknowledged the app declines, and the lock is asked for again.
		await clearing.WaitForFunctionAsync("async () => { window.handle = await tab.script.acquireAlone(tab.db, 'blobs', 1500); return window.handle !== null; }", null, new() { Timeout = 30_000, PollingInterval = 500 });
		Assert.That(await clearing.EvaluateAsync<bool>("async () => { const cleared = await tab.script.clearAlone(tab.db, 'blobs', tab.log, window.handle); tab.script.releaseAlone(tab.db, window.handle); return cleared; }"), Is.True);
		await app.GetByTestId("itemName").FillAsync("made after the clear");
		await app.GetByTestId("btnAdd").ClickAsync();
		await Task.Delay(1500);

		Assert.That(await clearing.EvaluateAsync<string[]>("async () => Array.from(await tab.script.getKeys(tab.db, 'blobs', tab.log, null, false, 100))"), Is.Empty, "neither the edit nor a cursor of the app's old copy is stored");
	}

	sealed record StreamCreated(Guid StreamId);

	async Task ExpectKeptAsync(IPage first, IPage second)
	{
		var asked = DateTime.UtcNow;
		Assert.That(await first.EvaluateAsync<string?>("() => tab.script.acquireAlone(tab.db, 'blobs', 20000)"), Is.Null);
		Assert.That(DateTime.UtcNow - asked, Is.LessThan(TimeSpan.FromSeconds(10)), "a busy answer ends the wait");
		await first.EvaluateAsync("() => tab.add('one')");
		await second.EvaluateAsync("() => tab.add('two')");
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "old", "one", "two" }), "nothing was cleared, and both tabs go on writing");
	}

	async Task<(IPage First, IPage Second)> OpenTwoTabsAsync()
	{
		var context = await NewContext();
		var first = await context.NewPageAsync();
		var second = await context.NewPageAsync();
		foreach (var page in new[] { first, second })
		{
			await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString()); // a page of the origin with no app in it
			await LoadScriptAsync(page);
		}
		await first.EvaluateAsync("() => tab.add('old')");
		return (first, second);
	}

	async Task LoadScriptAsync(IPage page)
		=> await page.EvaluateAsync(
			"""
			async () => {
				const script = await import('/_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js');
				const tab = window.tab = { script, db: 'handover', declines: false, answerDelay: 0, asked: 0, told: [] };
				tab.add = key => script.addBlob(tab.db, 'blobs', 'log', key, new Uint8Array([1]), null);
				script.listenForYieldRequests(tab.db, 'blobs', {
					invokeMethodAsync: async (method, argument) => {
						if (method === 'CompleteYield') {
							tab.told.push(argument);
						} else {
							tab.asked++;
							await new Promise(done => setTimeout(done, tab.answerDelay));
						}
						return tab.declines;
					},
				});
				await script.initialize(tab.db, 'blobs');
			}
			""");

	async Task<string[]> ReadKeysAsync(IPage page)
		=> (await page.EvaluateAsync<string[]>("async () => Array.from(await tab.script.getKeys(tab.db, 'blobs', 'log', null, false, 100))"))
			.Order()
			.ToArray()
			;
}
