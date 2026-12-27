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

	/// <summary>
	/// The browser refuses the open itself (it throws at once, as with storage turned off). The caller gets that error, not one
	/// of the script's own, and the failed open is not kept: the next call opens the database.
	/// </summary>
	[Test]
	public async Task Should_pass_on_an_open_the_browser_refused_and_open_again_at_the_next_call()
	{
		var page = await (await NewContext()).NewPageAsync();
		await page.AddInitScriptAsync("{ const open = IDBFactory.prototype.open; window.refused = true; IDBFactory.prototype.open = function (...args) { if (window.refused) { throw new DOMException('injected: storage is refused', 'SecurityError'); } return open.apply(this, args); }; }");
		await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());

		var refused = await page.EvaluateAsync<string>("async () => { const script = await import('/_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js'); return script.initialize('handover', 'blobs').then(() => 'opened', e => `${e.name}: ${e.message}`); }");
		Assert.That(refused, Is.EqualTo("SecurityError: injected: storage is refused"));

		await page.EvaluateAsync("() => { window.refused = false; }");
		await LoadScriptAsync(page);
		await page.EvaluateAsync("() => tab.add('after')");
		Assert.That(await ReadKeysAsync(page), Is.EqualTo(new[] { "after" }));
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

	/// <summary>One tab let go, a third keeps the database, the clear is given up: the first writes on, though the third stays open and idle.</summary>
	[Test]
	public async Task Should_let_a_tab_write_on_when_a_third_one_kept_the_database()
	{
		var (first, second) = await OpenTwoTabsAsync();
		var third = await first.Context.NewPageAsync();
		await third.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
		await LoadScriptAsync(third);
		await third.EvaluateAsync("() => { tab.declines = true; tab.answerDelay = 200; }"); // after the second let go

		Assert.That(await ClearAsync(first), Is.False);

		await second.EvaluateAsync("() => tab.add('two')").WaitAsync(TimeSpan.FromSeconds(5));
		await first.EvaluateAsync("() => tab.add('one')").WaitAsync(TimeSpan.FromSeconds(5));
		Assert.That(await second.EvaluateAsync<bool[]>("() => tab.told"), Is.EqualTo(new[] { false }));
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "old", "one", "two" }));
	}

	/// <summary>A tab still opening while another clears, frozen and back before it had the lock: it opens once the other is done.</summary>
	[TestCase("document", "freeze", "resume")]
	[TestCase("window", "pagehide", "pageshow")]
	public async Task Should_open_after_a_freeze_while_another_tab_clears(string target, string away, string back)
	{
		var (first, _) = await OpenTwoTabsAsync();
		var handle = await first.EvaluateAsync<string>("() => tab.script.acquireAlone(tab.db, 'blobs', 3000)");
		var third = await first.Context.NewPageAsync();
		await third.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
		var opening = LoadScriptAsync(third);
		await Task.Delay(300);
		await third.EvaluateAsync($"() => {{ for (const kind of ['{away}', '{back}']) {{ {target}.dispatchEvent(Object.assign(new Event(kind), {{ persisted: true }})); }} }}");
		await first.EvaluateAsync("handle => tab.script.releaseAlone(tab.db, handle)", handle);

		await opening.WaitAsync(TimeSpan.FromSeconds(8));
		await third.EvaluateAsync("() => tab.add('third')").WaitAsync(TimeSpan.FromSeconds(8));
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "old", "third" }));
	}

	/// <summary>The app switches streams while a write waits: the write fails, and the page lives on.</summary>
	[Test]
	public async Task Should_fail_a_waiting_write_when_the_database_is_closed()
	{
		var (first, second) = await OpenTwoTabsAsync();
		var handle = await first.EvaluateAsync<string>("() => tab.script.acquireAlone(tab.db, 'blobs', 3000)");
		await second.EvaluateAsync("() => { window.late = tab.add('late').then(() => 'stored', e => e.message); }");

		await second.EvaluateAsync("() => tab.script.closeDatabase(tab.db)").WaitAsync(TimeSpan.FromSeconds(8));

		Assert.That(await second.EvaluateAsync<string>("() => window.late").WaitAsync(TimeSpan.FromSeconds(8)), Does.Contain("not stored"));
		await first.EvaluateAsync("handle => tab.script.releaseAlone(tab.db, handle)", handle);
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "old" }));
		await second.EvaluateAsync("() => tab.add('again')").WaitAsync(TimeSpan.FromSeconds(8)); // used again, it opens again
	}

	[Test]
	public async Task Should_hold_no_lock_of_a_database_closed_while_its_storage_answered()
	{
		var (first, second) = await OpenTwoTabsAsync();
		await second.EvaluateAsync("() => { tab.answerDelay = 300; }");
		var clearing = ClearAsync(first);
		await Task.Delay(100);
		await second.EvaluateAsync("() => tab.script.closeDatabase(tab.db)");
		await clearing;
		await Task.Delay(500);

		Assert.That(await CountLocksAsync(first), Is.EqualTo(1), "only the first tab's");
		Assert.That(await ClearAsync(first), Is.True);
	}

	/// <summary>
	/// Three tabs open, write, freeze, resume, ask, clear, refill and close at random moments. Whatever the order: every write ends, each
	/// open tab holds one lock, and what a tab was told is stored is in the log, or was there for a clear's own check to see.
	/// The app's part is played as Synqra plays it: a tab's own edits wait while it clears, and a tab told its copy is gone reloads.
	/// </summary>
	[Test]
	public async Task Should_lose_hang_and_leak_nothing_whatever_three_tabs_do([Range(1, 8)] int seed)
	{
		const int rounds = 12;
		var random = new Random(seed);
		var context = await NewContext();
		var pages = new List<IPage>();
		var names = new List<string>();
		for (var i = 0; i < 3; i++)
		{
			names.Add($"{i}g0");
			pages.Add(await OpenRandomTabAsync(context, names[i]));
		}
		var stored = new HashSet<string>();
		var refused = new HashSet<string>();
		var seen = new HashSet<string>();
		var clears = 0;
		var history = new List<string>();
		string Tell(string what) => $"seed {seed}: {what}{Environment.NewLine}{string.Join(Environment.NewLine, history)}";

		for (var round = 0; round < rounds; round++)
		{
			var steps = pages.Select(_ => Enumerable.Range(0, random.Next(3, 8)).Select(_ => PickStep(random)).ToArray()).ToArray();
			var dying = random.Next(100) < 15 ? random.Next(pages.Count) : -1; // the tab is closed in the middle of whatever it does
			var dies = random.Next(0, 150);
			history.Add($"round {round}: {string.Join(" | ", steps.Select(x => string.Join(" ", x)))}{(dying < 0 ? "" : $"; tab {dying} dies after {dies} ms")}");
			var playing = Task.WhenAll(pages.Select((page, i) => PlayAsync(page, steps[i])));
			if (dying >= 0)
			{
				await Task.Delay(dies);
				await pages[dying].CloseAsync();
			}
			Assert.That(await Task.WhenAny(playing, Task.Delay(20_000)), Is.SameAs(playing), Tell("a page does not answer"));
			var results = await playing;
			if (dying >= 0)
			{
				// What the dead one was told is not known: its keys of this round are in no list. What a clear of its own may have taken is.
				var dead = names[dying];
				names[dying] = $"{dying}g{round + 1}";
				pages[dying] = await OpenRandomTabAsync(context, names[dying]);
				seen.UnionWith(await pages[dying].EvaluateAsync<string[]>("dead => Object.keys(localStorage).filter(key => key.startsWith(`clearing:${dead}:`)).flatMap(key => JSON.parse(localStorage.getItem(key)))", dead));
			}
			foreach (var result in results)
			{
				Assert.That(result.Hangs, Is.Empty, Tell("a write or a clear never ended"));
				Assert.That(result.OverOld, Is.Empty, Tell("a write begun after another tab's clear was stored by a tab still showing the old copy"));
				stored.UnionWith(result.Stored);
				refused.UnionWith(result.Refused);
				seen.UnionWith(result.Seen);
				clears += result.Clears;
			}
			var locks = await pages[0].EvaluateAsync<string>("tries => tab.locks(tries)", dying >= 0 ? 600 : 60); // a closed tab's locks go once the browser has torn it down: seconds, under load
			Assert.That(locks, Is.EqualTo("3 shared"), Tell($"a lock leaked, or one is missing: {locks}"));
			var log = (await ReadKeysAsync(pages[0])).ToHashSet();
			Assert.That(stored.Where(key => !log.Contains(key) && !seen.Contains(key)), Is.Empty, Tell("told it is stored, and no clear saw it"));
			Assert.That(log.Where(refused.Contains), Is.Empty, Tell("told it is not stored, and it is"));
			for (var i = 0; i < pages.Count; i++)
			{
				if (results[i].Stale)
				{
					await pages[i].ReloadAsync();
					await LoadScriptAsync(pages[i]);
					names[i] = $"{i}r{round + 1}";
					await pages[i].EvaluateAsync(RandomTabScript, names[i]);
				}
			}
		}
		TestContext.Out.WriteLine($"seed {seed}: {stored.Count} writes stored, {refused.Count} refused, {clears} clears");
		Assert.That(stored, Is.Not.Empty);
		Assert.That(clears, Is.GreaterThan(0), Tell("nothing was ever cleared: the test would prove little"));
	}

	string PickStep(Random random)
	{
		var pick = random.Next(100);
		return pick < 36 ? "write"
			: pick < 45 ? "freeze"
			: pick < 49 ? "pagehide"
			: pick < 58 ? "resume"
			: pick < 62 ? "pageshow"
			: pick < 78 ? "clear"
			: pick < 85 ? "close"
			: pick < 88 ? "decline"
			: pick < 91 ? "failget"
			: pick < 94 ? "slow"
			: $"wait{random.Next(5, 60)}"
			;
	}

	async Task<IPage> OpenRandomTabAsync(IBrowserContext context, string name)
	{
		var page = await context.NewPageAsync();
		await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
		await LoadScriptAsync(page);
		await page.EvaluateAsync(RandomTabScript, name);
		return page;
	}

	/// <summary>The tab's round; of a tab closed in the middle of it, nothing.</summary>
	async Task<TabRound> PlayAsync(IPage page, string[] steps)
	{
		TabRound result;
		try
		{
			result = await page.EvaluateAsync<TabRound>("steps => tab.play(steps)", steps);
		}
		catch (PlaywrightException ex) when (page.IsClosed)
		{
			TestContext.Out.WriteLine($"a tab was closed in its round, as the round asked: {ex.Message}"); // tolerable: that is the step
			result = new TabRound();
		}
		return result;
	}

	sealed class TabRound
	{
		public string[] Stored { get; set; } = [];

		public string[] Refused { get; set; } = [];

		public string[] Seen { get; set; } = [];

		public string[] Hangs { get; set; } = [];

		public string[] OverOld { get; set; } = [];

		public int Clears { get; set; }

		public bool Stale { get; set; }
	}

	const string RandomTabScript =
		"""
		index => {
			let clearing = null; // as the event log does: this tab's own edits wait while it clears, and those under way end before its check
			let failGets = 0, openDelay = 0; // IndexedDB at its worst: the reset count cannot be read, the database opens slowly
			const get = IDBObjectStore.prototype.get;
			IDBObjectStore.prototype.get = function (key) {
				if (key === '#synqra-epoch' && failGets > 0) { failGets--; throw new Error('injected: the reset count cannot be read'); }
				return get.call(this, key);
			};
			const open = indexedDB.open.bind(indexedDB);
			IDBFactory.prototype.open = function (...args) {
				if (openDelay === 0) { return open(...args); }
				const late = {};
				setTimeout(() => {
					const request = open(...args);
					for (const kind of ['onsuccess', 'onerror', 'onblocked', 'onupgradeneeded']) {
						request[kind] = event => {
							if (request.readyState === 'done') { late.result = request.result; late.error = request.error; }
							late[kind]?.(event);
						};
					}
				}, openDelay);
				return late;
			};
			const page = Math.random().toString(36).slice(2, 8);
			let count = 0;
			// How many clears this tab's copy has seen. A tab counts a clear of its own while it still holds the lock alone, and no
			// other tab takes the database in that time. So a write that begins with the count past the tab's own began after that
			// clear: stored, it landed over the old copy.
			const clears = () => +(localStorage.getItem('clears') ?? 0);
			let copyOf = clears();
			// A tab's copy begins when it first holds the database: the tab reads the log, which takes the database, and counts from
			// there. Once it closes the database its next use opens a new copy at a moment nobody sees: unknown (never old) until a
			// write begun after the close is stored, which the tab did holding the database, or the round's end, where it reads again.
			const unknown = Infinity;
			let closing = null, closes = 0;
			const takeCopy = () => tab.script.getKeys(tab.db, 'blobs', 'log', null, false, 10000).then(() => { copyOf = clears(); }, () => { copyOf = unknown; });
			takeCopy();
			const bounded = (promise, ms) => Promise.race([promise, new Promise(done => setTimeout(() => done('hangs'), ms))]);
			const pause = ms => new Promise(done => setTimeout(done, ms));
			tab.locks = async tries => {
				let state = await navigator.locks.query();
				for (let i = 0; i < tries && (state.pending.length > 0 || state.held.length !== 3); i++) {
					await pause(50);
					state = await navigator.locks.query();
				}
				const tell = locks => locks.map(x => `${x.name.split(':')[0]}/${x.mode}/${x.clientId.slice(0, 6)}`).join(' ');
				const summary = state.held.length + ' ' + [...new Set(state.held.map(x => x.mode))].join() + (state.pending.length > 0 ? `, ${state.pending.length} waiting` : '');
				return summary === '3 shared' ? summary : `${summary}: held ${tell(state.held)}; waiting ${tell(state.pending)}`;
			};
			tab.play = async steps => {
				const result = { stored: [], refused: [], seen: [], hangs: [], overOld: [], clears: 0, stale: false };
				tab.declines = false;
				Object.keys(localStorage).filter(key => key.startsWith(`clearing:${index}:`)).forEach(key => localStorage.removeItem(key)); // the last round's were told
				const writes = new Set(), ends = [];
				const write = async () => {
					const key = `t${index}-${page}-${count++}`;
					while (clearing) { await clearing; }
					const old = clears() > copyOf;
					const reopens = copyOf === unknown && closing === null, closed = closes;
					const writing = tab.add(key).then(() => {
						result.stored.push(key);
						if (old) { result.overOld.push(key); }
						if (reopens && copyOf === unknown && closes === closed) { copyOf = clears(); }
					}, () => result.refused.push(key));
					writes.add(writing);
					await writing;
					writes.delete(writing);
				};
				const clear = async () => {
					if (!clearing) {
						let done;
						clearing = new Promise(end => done = end);
						let handle = null;
						const closed = closes;
						const note = `clearing:${index}:${count++}`; // outlives the tab: one closed later in the round cannot say what its clears took
						try {
							handle = await tab.script.acquireAlone(tab.db, 'blobs', 250);
							if (handle !== null) {
								await Promise.all(writes);
								const seen = Array.from(await tab.script.getKeys(tab.db, 'blobs', 'log', null, false, 10000));
								localStorage.setItem(note, JSON.stringify(seen));
								if (await tab.script.clearAlone(tab.db, 'blobs', 'log', handle)) {
									result.clears++;
									result.seen.push(...seen);
									localStorage.setItem('clears', clears() + 1);
									copyOf = closes === closed ? clears() : unknown; // closed while it cleared: its next use opens another copy
									await pause(Math.random() * 30); // the refill
								}
							}
						} catch (error) {
							result.refused.push('clear: ' + error.message); // closed under it, or its own copy was the old one
						} finally {
							if (handle !== null) { tab.script.releaseAlone(tab.db, handle); }
							clearing = null;
							done();
						}
					}
				};
				for (const step of steps) {
					if (step === 'write') { ends.push([step, write()]); }
					else if (step === 'clear') { ends.push([step, clear()]); }
					else if (step === 'freeze' || step === 'resume') { document.dispatchEvent(new Event(step)); }
					else if (step === 'pagehide' || step === 'pageshow') { window.dispatchEvent(Object.assign(new Event(step), { persisted: true })); }
					else if (step === 'decline') { tab.declines = !tab.declines; }
					else if (step === 'failget') { failGets = 1 + Math.floor(Math.random() * 2); }
					else if (step === 'slow') { openDelay = 1 + Math.random() * 60; }
					else if (step === 'close') {
						const closed = closing = tab.script.closeDatabase(tab.db).finally(() => { closing = closing === closed ? null : closing; });
						ends.push([step, closed]);
						copyOf = unknown;
						closes++;
						failGets = Math.random() < 0.5 ? 1 : failGets; // the new copy often begins with a reset count it cannot read
					}
					else { await pause(+step.slice(4)); }
					await pause(Math.random() * 8);
				}
				document.dispatchEvent(new Event('resume'));
				openDelay = 0;
				ends.push(['open', tab.listen()]);
				for (const [step, end] of ends) {
					if (await bounded(end.then(() => 'ended', () => 'failed'), 9000) === 'hangs') { result.hangs.push(step); }
				}
				const old = clears() > copyOf; // once the tab's own clears ended, before it reads again: its last write is one more over the copy it had
				const last = await bounded(tab.add(`t${index}-${page}-last${count++}`).then(() => 'ended', e => e.message.includes('Reload') ? 'stale' : 'failed'), 9000);
				if (last === 'ended' && old) { result.overOld.push('last write'); }
				await takeCopy();
				if (last === 'hangs') { result.hangs.push('last write'); }
				else { result.stored.push(...Array.from(await tab.script.getKeys(tab.db, 'blobs', 'log', null, false, 10000)).filter(key => key.startsWith(`t${index}-${page}-last${count - 1}`))); }
				result.stale = tab.told.includes(true);
				return result;
			};
		}
		""";

	async Task<bool> ClearAsync(IPage page)
		=> await page.EvaluateAsync<bool>("async () => { const handle = await tab.script.acquireAlone(tab.db, 'blobs', 1500); const cleared = handle !== null && await tab.script.clearAlone(tab.db, 'blobs', 'log', handle); if (handle !== null) { tab.script.releaseAlone(tab.db, handle); } return cleared; }");

	/// <summary>The locks held once nobody waits for one any more.</summary>
	async Task<int> CountLocksAsync(IPage page)
	{
		await page.WaitForFunctionAsync("async () => (await navigator.locks.query()).pending.length === 0");
		return await page.EvaluateAsync<int>("async () => (await navigator.locks.query()).held.length");
	}

	/// <summary>
	/// The clearing tab's connection was dropped, and opens again slowly. Meanwhile the tab loses the lock, and the other tab writes. The
	/// clear then deletes nothing: it looks again inside its transaction.
	/// </summary>
	[TestCase("freeze")]
	[TestCase("release")]
	public async Task Should_clear_nothing_once_the_lock_was_lost_while_the_database_opened(string how)
	{
		var (first, second) = await OpenTwoTabsAsync();
		await first.EvaluateAsync("async () => { window.handle = await tab.script.acquireAlone(tab.db, 'blobs', 1500); }");
		Assert.That(await first.EvaluateAsync<string?>("() => window.handle"), Is.Not.Null);
		// A version change, as an upgrade makes it: every connection of the library closes, and the next use opens a new one.
		await second.EvaluateAsync("() => new Promise((done, fail) => { const raising = indexedDB.open(tab.db, 50); raising.onsuccess = () => { raising.result.close(); done(); }; raising.onerror = () => fail(raising.error); })");
		await first.EvaluateAsync(
			"""
			() => {
				const open = indexedDB.open.bind(indexedDB);
				IDBFactory.prototype.open = function (...args) {
					const late = {};
					setTimeout(() => { const request = open(...args); request.onsuccess = event => { late.result = request.result; late.onsuccess(event); }; request.onerror = event => { late.error = request.error; late.onerror(event); }; }, 1500);
					return late;
				};
				window.wiping = tab.script.clearAlone(tab.db, 'blobs', 'log', window.handle);
			}
			""");

		await first.EvaluateAsync(how == "freeze" ? "() => document.dispatchEvent(new Event('freeze'))" : "() => tab.script.releaseAlone(tab.db, window.handle)");
		await second.EvaluateAsync("() => tab.add('of the other tab')");

		Assert.That(await first.EvaluateAsync<bool>("() => window.wiping"), Is.False, "nothing was cleared, and its caller hears so");
		Assert.That(await ReadKeysAsync(second), Is.EqualTo(new[] { "of the other tab", "old" }));
		await first.EvaluateAsync("() => { document.dispatchEvent(new Event('resume')); return tab.add('after'); }");
		Assert.That(await ReadKeysAsync(second), Is.EqualTo(new[] { "after", "of the other tab", "old" }), "neither tab's copy is gone: both write on");
		Assert.That(await second.EvaluateAsync<bool>("() => tab.told.includes(true)"), Is.False);
	}

	/// <summary>
	/// A tab could not read the reset count when it opened. Asked to let go, it reads it first, so back after the clear it knows its copy
	/// is gone; while it still cannot read it, it keeps the database.
	/// </summary>
	[TestCase(1, true)]
	[TestCase(2, false)]
	public async Task Should_let_go_only_with_a_reset_count_to_compare_once_back(int failures, bool letsGo)
	{
		var context = await NewContext();
		var first = await context.NewPageAsync();
		var second = await context.NewPageAsync();
		await second.AddInitScriptAsync($"{{ const get = IDBObjectStore.prototype.get; let left = {failures}; IDBObjectStore.prototype.get = function (key) {{ if (key === '#synqra-epoch' && left-- > 0) {{ throw new Error('injected'); }} return get.call(this, key); }}; }}");
		foreach (var page in new[] { first, second })
		{
			await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
			await LoadScriptAsync(page);
		}
		await first.EvaluateAsync("() => tab.add('old')");
		Assert.That(await ReadKeysAsync(second), Is.EqualTo(new[] { "old" }), "the tab works, its count unread");

		Assert.That(await ClearAsync(first), Is.EqualTo(letsGo));

		var written = await second.EvaluateAsync<string>("() => tab.add('over the old copy').then(() => 'stored', e => e.message)");
		if (letsGo)
		{
			Assert.That(written, Does.Contain("another page cleared this local log"));
			await second.WaitForFunctionAsync("() => tab.told.length === 1 && tab.told[0]");
			Assert.That(await ReadKeysAsync(first), Is.Empty);
		}
		else
		{
			Assert.That(written, Is.EqualTo("stored"));
			Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "old", "over the old copy" }));
		}
	}

	/// <summary>
	/// A tab that could not read the reset count when it opened freezes before anyone asks it, and another tab clears. Back, it has no
	/// count to compare for its copy: it cannot tell, so it writes nothing more.
	/// </summary>
	[Test]
	public async Task Should_refuse_the_writes_of_a_tab_back_from_a_freeze_with_no_reset_count_for_its_copy()
	{
		var context = await NewContext();
		var first = await context.NewPageAsync();
		var second = await context.NewPageAsync();
		await second.AddInitScriptAsync("{ const get = IDBObjectStore.prototype.get; let left = 1; IDBObjectStore.prototype.get = function (key) { if (key === '#synqra-epoch' && left-- > 0) { throw new Error('injected'); } return get.call(this, key); }; }");
		foreach (var page in new[] { first, second })
		{
			await page.GotoAsync(new Uri(_server, "_content/Synqra.BlobStorage.IndexedDb/indexedDbJsInterop.js").ToString());
			await LoadScriptAsync(page);
		}
		await first.EvaluateAsync("() => tab.add('old')");
		Assert.That(await ReadKeysAsync(second), Is.EqualTo(new[] { "old" }), "the tab works, its count unread");

		await second.EvaluateAsync("() => document.dispatchEvent(new Event('freeze'))");
		Assert.That(await ClearAsync(first), Is.True, "a frozen tab is not waited for");
		await second.EvaluateAsync("() => document.dispatchEvent(new Event('resume'))");

		Assert.That(await second.EvaluateAsync<string>("() => tab.add('over the old copy').then(() => 'stored', e => e.message)"), Does.Contain("another page cleared this local log"));
		await second.WaitForFunctionAsync("() => tab.told.length === 1 && tab.told[0]");
		Assert.That(await ReadKeysAsync(first), Is.Empty);
	}

	/// <summary>The time a tab is away is not the write's time: what was written as the tab froze is stored once the tab is back.</summary>
	[Test]
	public async Task Should_store_a_write_that_waited_through_a_freeze_longer_than_its_time_limit()
	{
		var (first, _) = await OpenTwoTabsAsync();
		await first.EvaluateAsync("() => { document.dispatchEvent(new Event('freeze')); window.late = tab.add('as it froze').then(() => 'stored', e => e.message); }");

		await Task.Delay(32_000);
		await first.EvaluateAsync("() => document.dispatchEvent(new Event('resume'))");

		Assert.That(await first.EvaluateAsync<string>("() => window.late"), Is.EqualTo("stored"));
		Assert.That(await ReadKeysAsync(first), Is.EqualTo(new[] { "as it froze", "old" }));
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

		if (told)
		{
			await second.WaitForFunctionAsync("() => tab.told.length === 1 && tab.told[0]", null, new() { Timeout = 5_000 }); // the message carries the new count: heard before any write
		}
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
				const listener = {
					invokeMethodAsync: async (method, argument) => {
						if (method === 'CompleteYield') {
							tab.told.push(argument);
						} else {
							tab.asked++;
							await new Promise(done => setTimeout(done, tab.answerDelay));
						}
						return tab.declines;
					},
				};
				tab.listen = async () => { // what opening the storage does
					script.listenForYieldRequests(tab.db, 'blobs', listener);
					await script.initialize(tab.db, 'blobs');
				};
				await tab.listen();
			}
			""");

	async Task<string[]> ReadKeysAsync(IPage page)
		=> (await page.EvaluateAsync<string[]>("async () => Array.from(await tab.script.getKeys(tab.db, 'blobs', 'log', null, false, 100))"))
			.Order()
			.ToArray()
			;
}
