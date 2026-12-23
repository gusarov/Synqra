using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Contoso.Playwright;

/// <summary>
/// The browser's event log over real IndexedDB, as Quotaly runs it: every record starts with the SBX data header. A record is a
/// pointer frame (its first byte names the slot of the schema record it was written with), and the build's schema record is
/// kept once in the same store, in the metadata partition. A record this build cannot read is reported,
/// never read past.
/// </summary>
[TestFixture]
[Category("LocalLog")]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class LocalLogBrowserTests : BrowserTest
{
	readonly HttpClient _server = new() { BaseAddress = new Uri(Environment.GetEnvironmentVariable("SYNQRA_CONTOSO_TEST_HOST") is { Length: > 0 } host ? host : "http://localhost:5063/") };

	[TearDown]
	public void DisposeServerClient() => _server.Dispose();

	[Test]
	public async Task Should_store_pointer_records_and_one_schema_record_and_read_them_back_after_a_reload()
	{
		var stream = await CreateServerStreamAsync();
		var page = await OpenFreshAsync(stream);
		await ExpectAsync(page, "welcome-count", "1");
		await page.GetByTestId("itemName").FillAsync("written here");
		await page.GetByTestId("btnAdd").ClickAsync();
		await ExpectAsync(page, "item-count", "2"); // the seeded Welcome item and this one

		var blobs = await ReadFirstBytesAsync(page, $"Events-{stream:N}");

		Assert.That(blobs.Count(x => x == 7), Is.EqualTo(1), "one schema record for this build (-4 as a zigzag varint)");
		Assert.That(blobs.Count(x => x == 2), Is.EqualTo(blobs.Length - 1).And.GreaterThan(1), "every record's first byte is the pointer itself: slot 1");
		Assert.That(await ReadVersionAsync(page, $"Events-{stream:N}"), Is.EqualTo(2), "the upgrade mark is the database's own version: \".upgrade/1\" is done at version 2");

		await page.ReloadAsync();
		await ExpectAsync(page, "ready", "ready");
		await ExpectAsync(page, "welcome-count", "1");
		await ExpectAsync(page, "item-count", "2");
		Assert.That((await ReadFirstBytesAsync(page, $"Events-{stream:N}")).Count(x => x == 7), Is.EqualTo(1), "a reload of the same build reuses its slot");
	}

	[Test]
	public async Task Should_keep_one_schema_record_for_two_tabs_of_one_build()
	{
		var stream = await CreateServerStreamAsync();
		var context = await NewContext();
		var first = await context.NewPageAsync();
		var second = await context.NewPageAsync();

		await Task.WhenAll(OpenAsync(first, stream), OpenAsync(second, stream)); // both claim a slot for the same schemas at once
		await ExpectAsync(first, "welcome-count", "1");
		await ExpectAsync(second, "welcome-count", "1");

		Assert.That((await ReadFirstBytesAsync(first, $"Events-{stream:N}")).Count(x => x == 7), Is.EqualTo(1));
	}

	/// <summary>
	/// A new build is published and every tab reloads onto it at the same time, as the master's version makes them. Each tab
	/// stalls for a random moment before every IndexedDB step, so their steps interleave differently on every run. They must end
	/// with one log: one schema record per build, no record lost or doubled, and no claim on the metadata lock left behind.
	/// <para>
	/// Every tab shows every record in the end, the other tabs' included: a tab's model follows the shared log whichever tab
	/// wrote to it, and whichever tab's upload the master stored.
	/// </para>
	/// </summary>
	[Test]
	public async Task Should_keep_one_log_when_every_tab_reloads_onto_a_new_build_at_once()
	{
		const int tabs = 4;
		var stream = await CreateServerStreamAsync();
		var context = await NewContext();
		await context.AddInitScriptAsync(StallingStorageScript);
		var pages = new List<IPage>();
		var sequence = new List<string>();
		var failures = new List<string>();
		for (var i = 0; i < tabs; i++)
		{
			var tab = i;
			var page = await context.NewPageAsync();
			page.Console += (_, message) =>
			{
				lock (sequence)
				{
					if (message.Text.Contains("[stage "))
					{
						sequence.Add($"tab {tab}: {message.Text[message.Text.IndexOf("[stage ", StringComparison.Ordinal)..]}");
					}
					else if (message.Type is "error" or "warning")
					{
						sequence.Add($"tab {tab}: ({message.Type}) {(message.Text.Length > 600 ? message.Text[..600] : message.Text)}");
					}
					if (message.Text.Contains("cannot be deserialized") || message.Text.Contains("Unhandled"))
					{
						failures.Add($"tab {tab}: {message.Text}");
					}
				}
			};
			page.PageError += (_, error) =>
			{
				lock (sequence)
				{
					failures.Add($"tab {tab}: {error}");
				}
			};
			pages.Add(page);
		}

		try
		{
		// The build before the model change, in every tab; each writes a record of its own.
		await Task.WhenAll(pages.Select(page => OpenAsync(page, stream, build: 1)));
		for (var i = 0; i < tabs; i++)
		{
			await AddItemAsync(pages[i], stream, $"before the deploy, tab {i}");
		}
		lock (sequence)
		{
			sequence.Add("---- the new build is published: every tab reloads ----");
		}

		// The new build, in every tab at once; each writes again as soon as it is up.
		await Task.WhenAll(pages.Select(async (page, i) =>
		{
			await Task.Delay(i * 37 % 90);
			await OpenAsync(page, stream, build: 2);
			await AddItemAsync(page, stream, $"after the deploy, tab {i}");
		}));

		// Every tab holds every record once, its own and the other tabs'.
		foreach (var page in pages)
		{
			await ExpectAsync(page, "item-count", (1 + 2 * tabs).ToString());
			await ExpectAsync(page, "welcome-count", "1");
		}
		var blobs = await ReadFirstBytesAsync(pages[0], $"Events-{stream:N}");
		lock (sequence)
		{
			Assert.That(failures, Is.Empty);
			Assert.That(sequence.Count(x => x.Contains("schema slot 1: written")), Is.EqualTo(1), "one tab of the old build wrote its schemas, the others found them");
			Assert.That(sequence.Count(x => x.Contains("schema slot 2: written")), Is.EqualTo(1), "one tab of the new build wrote its schemas, the others found them");
		}
		Assert.That(blobs.Count(x => x == 7), Is.EqualTo(2), "one schema record per build");
		Assert.That(blobs.Count(x => x == 4), Is.GreaterThanOrEqualTo(tabs), "the new build's records point at slot 2");
		Assert.That(blobs.Where(x => x != 7 && x != 2 && x != 4), Is.Empty, "nothing but schema records and records: no claim on the metadata lock is left");
		Assert.That(await ReadVersionAsync(pages[0], $"Events-{stream:N}"), Is.EqualTo(2));
		}
		finally
		{
			// What every tab did, in order, whatever the outcome: a failure is read from it.
			for (var i = 0; i < pages.Count; i++)
			{
				var state = await pages[i].EvaluateAsync<string>("() => ['item-count', 'welcome-count', 'online'].map(id => id + '=' + (document.querySelector('[data-testid=\"' + id + '\"]')?.textContent ?? '-')).join(' ') + ' items: ' + [...document.querySelectorAll('[data-testid=\"item\"]')].map(x => x.textContent).sort().join(' | ')");
				lock (sequence)
				{
					sequence.Add($"tab {i}: at the end {state}");
				}
			}
			lock (sequence)
			{
				TestContext.Out.WriteLine(string.Join(Environment.NewLine, sequence));
			}
		}
	}

	/// <summary>
	/// Two tabs of one browser share the log and have a model each. A tab's replication walks the whole log, so it uploads another
	/// tab's event itself; whichever tab uploads it, both show it. Tab B is stopped between folding its own write in and telling
	/// its replication; tab A, cut off from the master, writes meanwhile. Tab B's upload is then the one the master stores, and the master
	/// pushes that event to nobody.
	/// </summary>
	[Test]
	public async Task Should_show_in_a_tab_another_tabs_write_that_the_tab_uploaded_itself()
	{
		var stream = await CreateServerStreamAsync();
		var context = await NewContext();
		var tabB = await context.NewPageAsync();
		await tabB.AddInitScriptAsync(HoldScript);
		await OpenAsync(tabB, stream);
		await ExpectAsync(tabB, "item-count", "1"); // the welcome item, from the master: the shared log holds it now
		var tabA = await context.NewPageAsync();
		await tabA.RouteWebSocketAsync(ReplicationSocket, _ => { }); // its socket leads nowhere: what tab A sends never reaches the master
		await OpenAsync(tabA, stream);
		await ExpectAsync(tabA, "item-count", "1");

		await tabB.GetByTestId("itemName").FillAsync("written in tab B");
		// Awaited after the release: the hold freezes tab B, and a click waits for its page to settle.
		var click = tabB.GetByTestId("btnAdd").ClickAsync();
		await PostAsync($"api/streams/{stream:D}/hold/held"); // tab B's write is in the log and in its model; its replication is not told yet
		// Tab B's hold holds up no write of tab A's: Chromium lets it through only once it aborts tab B's transaction, a minute on.
		await AddItemAsync(tabA, stream, "written in tab A").WaitAsync(TimeSpan.FromSeconds(30));
		await PostAsync($"api/streams/{stream:D}/hold/release");
		await click;

		await ExpectAsync(tabB, "item-count", "3");
		await ExpectAsync(tabA, "item-count", "3");
		Assert.That(await ReadItemsAsync(tabB), Is.EquivalentTo(new[] { "Welcome", "written in tab A", "written in tab B" }));
	}

	/// <summary>
	/// With no connection the tabs still share the log: a write in one tab shows in the other, which learns of it from the log
	/// itself, not from the master.
	/// </summary>
	[Test]
	public async Task Should_show_in_a_tab_another_tabs_write_with_no_connection()
	{
		var stream = await CreateServerStreamAsync();
		var context = await NewContext();
		var tabA = await context.NewPageAsync();
		var tabB = await context.NewPageAsync();
		var socketsOfB = 0;
		await tabA.RouteWebSocketAsync(ReplicationSocket, _ => { }); // the master never answers either tab
		await tabB.RouteWebSocketAsync(ReplicationSocket, _ => Interlocked.Increment(ref socketsOfB));
		await OpenAsync(tabA, stream);
		await OpenAsync(tabB, stream);
		await ExpectAsync(tabA, "online", "offline");
		await ExpectAsync(tabB, "online", "offline");

		await AddItemAsync(tabA, stream, "written with no connection");

		await ExpectAsync(tabB, "item-count", "1");
		Assert.That(await ReadItemsAsync(tabB), Is.EquivalentTo(new[] { "written with no connection" }));
		Assert.That(Volatile.Read(ref socketsOfB), Is.EqualTo(1), "tab B heard of the write from the log, not from a new connection's walk of it");
	}

	// The page's hold (SeedingPage.HoldForTest): a synchronous request the host answers once the test lets the tab go.
	const string HoldScript =
		"""
		window.synqraContosoHold = url => { const request = new XMLHttpRequest(); request.open('POST', url, false); request.send(); };
		""";

	Regex ReplicationSocket => new("/api/synqra/ws");

	async Task PostAsync(string path)
	{
		using var response = await _server.PostAsync(path, null);
		response.EnsureSuccessStatusCode();
	}

	async Task<string[]> ReadItemsAsync(IPage page)
		=> await page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('[data-testid=\"item\"]')].map(x => x.textContent)");

	/// <summary>
	/// A tab died while it held the metadata lock: its claim is still in the store. A tab of a new build needs the lock for its
	/// schema slot; it waits until the dead tab's claim has expired, deletes it and goes on.
	/// </summary>
	[Test]
	public async Task Should_take_over_the_metadata_lock_of_a_tab_that_died_holding_it()
	{
		var stream = await CreateServerStreamAsync();
		var context = await NewContext();
		var stays = await context.NewPageAsync();
		await OpenAsync(stays, stream, build: 1);
		await AddItemAsync(stays, stream, "before the tab died");
		// What the dead tab left: its claim in the metadata partition, a second and a half from expiring.
		var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1500;
		var claim = $"c0deadd0103280008000000000000003{Guid.CreateVersion7():N}";
		await stays.EvaluateAsync(PlantScript, new object[] { $"Events-{stream:N}", claim, System.Text.Encoding.ASCII.GetBytes($"deadtab {expires}").Select(x => (int)x).ToArray() });

		var next = await context.NewPageAsync();
		await OpenAsync(next, stream, build: 2);
		await AddItemAsync(next, stream, "after the tab died"); // its first write needs the lock, for the new build's slot

		Assert.That(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Is.GreaterThanOrEqualTo(expires), "the claim is waited out, not taken from a tab that may live");
		var blobs = await ReadFirstBytesAsync(next, $"Events-{stream:N}");
		Assert.That(blobs.Count(x => x == 7), Is.EqualTo(2), "the new build's schema record is written once the lock is taken");
		Assert.That(blobs.Where(x => x != 7 && x != 2 && x != 4), Is.Empty, "the dead tab's claim is deleted, and this tab's own released");
	}

	// Every IndexedDB step of a tab waits a random moment first, the tab frozen meanwhile: tabs fall asleep between their steps.
	const string StallingStorageScript =
		"""
		(() => {
			const stall = most => { const until = performance.now() + Math.random() * most; while (performance.now() < until) { } };
			const transaction = IDBDatabase.prototype.transaction;
			IDBDatabase.prototype.transaction = function (...args) { stall(12); return transaction.apply(this, args); };
			const open = IDBFactory.prototype.open;
			IDBFactory.prototype.open = function (...args) { stall(40); return open.apply(this, args); };
		})()
		""";

	// Adds an item and waits until the log holds it: a page shows its own item before the record is written, and a reload in
	// between would take the item with it (a tab reloads onto a new build only once its writes are in).
	async Task AddItemAsync(IPage page, Guid stream, string name)
	{
		await page.GetByTestId("itemName").FillAsync(name);
		await page.GetByTestId("btnAdd").ClickAsync();
		await WaitUntilAsync(() => page.EvaluateAsync<bool>(HoldsTextScript, new object[] { $"Events-{stream:N}", name }).GetAwaiter().GetResult(), $"the log holds \"{name}\"");
	}

	// Whether any record of a store holds the text (an item's name is in its record as it is).
	const string HoldsTextScript =
		"""
		([storeName, text]) => new Promise((resolve, reject) => {
			const open = indexedDB.open('Synqra-' + storeName);
			open.onerror = () => reject(open.error);
			open.onsuccess = () => {
				const db = open.result;
				const prefix = storeName + '§';
				const request = db.transaction('blobs', 'readonly').objectStore('blobs').getAll(IDBKeyRange.bound(prefix, prefix + '￿'));
				request.onerror = () => reject(request.error);
				request.onsuccess = () => { db.close(); resolve(request.result.some(r => new TextDecoder('latin1').decode(new Uint8Array(r.bin)).includes(text))); };
			};
		})
		""";

	/// <summary>Synqra only reports: the page does not open the stream, and nothing after the record is applied.</summary>
	[Test]
	public async Task Should_report_a_record_it_cannot_read_and_not_read_past_it()
	{
		var stream = await CreateServerStreamAsync();
		var page = await OpenFreshAsync(stream);
		await ExpectAsync(page, "welcome-count", "1");
		var errors = new List<string>();
		page.Console += (_, message) =>
		{
			lock (errors)
			{
				errors.Add(message.Text);
			}
		};
		page.PageError += (_, error) =>
		{
			lock (errors)
			{
				errors.Add(error);
			}
		};
		// A record as a build before the data header wrote it: it starts with a type id (ComponentAddedEvent, 83 01).
		await page.EvaluateAsync(PlantScript, new object[] { $"Events-{stream:N}", $"{stream:N}ffffffffffff7fffbfffffffffffffff", new[] { 0x83, 0x01, 0x10, 0x20, 0x30 } });

		await page.ReloadAsync();

		await WaitUntilAsync(() =>
		{
			lock (errors)
			{
				return errors.Any(x => x.Contains("cannot be deserialized by this build"));
			}
		}, "the unreadable record is reported");
		Assert.That(await page.GetByTestId("ready").CountAsync(), Is.EqualTo(0), "the stream is not opened over a record that cannot be read");
	}

	// The version of a store's database.
	async Task<int> ReadVersionAsync(IPage page, string storeName)
		=> await page.EvaluateAsync<int>(
			"""
			storeName => new Promise((resolve, reject) => {
				const open = indexedDB.open('Synqra-' + storeName);
				open.onerror = () => reject(open.error);
				open.onsuccess = () => { const version = open.result.version; open.result.close(); resolve(version); };
			})
			""", storeName);

	// The first byte of every blob of a store, in key order, but the replicator's state (a metadata record of its own). A store has a database of its own.
	async Task<int[]> ReadFirstBytesAsync(IPage page, string storeName)
		=> await page.EvaluateAsync<int[]>(
			"""
			storeName => new Promise((resolve, reject) => {
				const open = indexedDB.open('Synqra-' + storeName);
				open.onerror = () => reject(open.error);
				open.onsuccess = () => {
					const db = open.result;
					const prefix = storeName + '§';
					const request = db.transaction('blobs', 'readonly').objectStore('blobs').getAll(IDBKeyRange.bound(prefix, prefix + '￿'));
					request.onerror = () => reject(request.error);
					request.onsuccess = () => { db.close(); resolve(request.result.filter(r => !(typeof r.json === 'string' && r.json.includes('.replication/'))).map(r => r.bin[0])); };
				};
			})
			""", storeName);

	const string PlantScript =
		"""
		([storeName, keyText, bytes]) => new Promise((resolve, reject) => {
			const open = indexedDB.open('Synqra-' + storeName);
			open.onerror = () => reject(open.error);
			open.onsuccess = () => {
				const db = open.result;
				const transaction = db.transaction('blobs', 'readwrite');
				transaction.objectStore('blobs').put({ compoundKey: storeName + '§' + keyText, storeName, keyText, bin: new Uint8Array(bytes) });
				transaction.oncomplete = () => { db.close(); resolve(); };
				transaction.onerror = () => reject(transaction.error);
			};
		})
		""";

	async Task<Guid> CreateServerStreamAsync()
	{
		using var response = await _server.PostAsync("api/streams", null);
		response.EnsureSuccessStatusCode();
		var created = await response.Content.ReadFromJsonAsync<StreamCreated>() ?? throw new InvalidOperationException("The server answered no stream.");
		return created.StreamId;
	}

	async Task<IPage> OpenFreshAsync(Guid stream)
	{
		var page = await (await NewContext()).NewPageAsync();
		await OpenAsync(page, stream);
		return page;
	}

	async Task OpenAsync(IPage page, Guid stream, int build = 2)
	{
		await page.GotoAsync(new Uri(_server.BaseAddress!, $"seeding?stream={stream:D}&build={build}&trace=1").ToString());
		await Expect(page.GetByTestId("ready")).ToBeVisibleAsync(new() { Timeout = 60_000 }); // a cold WASM start
	}

	async Task ExpectAsync(IPage page, string testId, string text) => await Expect(page.GetByTestId(testId)).ToHaveTextAsync(text, new() { Timeout = 30_000 });

	async Task WaitUntilAsync(Func<bool> condition, string what)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
		while (!condition() && DateTime.UtcNow < deadline)
		{
			await Task.Delay(250);
		}
		Assert.That(condition(), Is.True, $"timed out waiting until {what}");
	}

	sealed record StreamCreated(Guid StreamId);
}
