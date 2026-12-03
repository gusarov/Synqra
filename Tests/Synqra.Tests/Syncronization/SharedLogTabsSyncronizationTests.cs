#if NET10_0_OR_GREATER
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synqra.AppendStorage;
using Synqra.AppendStorage.BlobStorage;
using Synqra.BinarySerializer;
using Synqra.Tests.SampleModels.Syncronization;
using Synqra.Tests.Simulator;
using Synqra.Tests.TestHelpers;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests.Syncronization;

/// <summary>
/// Two tabs of one browser: one shared event log, a replication and a model each. Every tab's send loop walks the whole log, so
/// it offers the other tab's events to the master as well. Whoever wrote an event, every tab's model folds it in: the log tells
/// each tab of the other's appends.
/// </summary>
internal class SharedLogTabsSyncronizationTests : BaseTest
{
	int PropagationTimeoutMs => 30_000;

	/// <summary>
	/// The master's push of A's event reaches B after B's send loop offered that event itself: B's log holds it, and B's model
	/// still has to fold it in.
	/// </summary>
	[Test]
	public async Task A_tab_folds_another_tabs_event_it_offered_before_the_master_pushed_it()
	{
		var streamId = Guid.NewGuid();
		var guard = new HoldingGuard();
		var nodeMaster = new SynqraTestNode(streamId, builder => builder.Services.AddSingleton<IInboundEventGuard>(guard), masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var store = new SharedBrowserLogTests.SharedTailStore();
		var tabA = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = nodeMaster.Port };
		var tabB = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = nodeMaster.Port };
		await tabA.Started;
		await tabB.Started;
		await WaitForOnlineAsync(tabA);
		await WaitForOnlineAsync(tabB);
		var reachedMaster = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var offeredByB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		guard.Hold = async () =>
		{
			reachedMaster.TrySetResult();
			await offeredByB.Task;
		};

		tabA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written in tab A" });
		await reachedMaster.Task; // A's upload holds the master's gate: nothing reaches B before B offers it
		var written = await EventsAsync(tabA.Events);
		Replication(tabB).Trigger(default!, []);
		await WaitUntilAsync(() => Replication(tabB).FramesSent >= written.Count, "tab B offers every event tab A wrote");
		offeredByB.TrySetResult();

		await WaitUntilAsync(() => SubjectsOf(tabB).Contains("written in tab A"), "tab B's model holds tab A's write");
	}

	/// <summary>
	/// B's send loop reached A's event first and B's copy is the one the master stored: the master pushes it to every other
	/// socket, never back to B. B's model still has to fold it in.
	/// </summary>
	[Test]
	public async Task A_tab_folds_another_tabs_event_the_master_stored_from_its_own_upload()
	{
		var streamId = Guid.NewGuid();
		var nodeMaster = new SynqraTestNode(streamId, builder => { }, masterHost: true, useRealEndpoint: true);
		await nodeMaster.Started;
		var store = new SharedBrowserLogTests.SharedTailStore();
		var tabA = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = ClosedPort }; // a tab whose socket is down
		var tabB = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = nodeMaster.Port };
		await tabA.Started;
		await tabB.Started;
		await WaitForOnlineAsync(tabB);
		var verdicts = new System.Collections.Concurrent.ConcurrentDictionary<Guid, EventVerdict>();
		Replication(tabB).EventSettled += verdict => verdicts[verdict.EventId] = verdict;

		tabA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written in tab A" });
		var written = await EventsAsync(tabA.Events);
		Replication(tabB).Trigger(default!, []);
		await WaitUntilAsync(() => written.All(ev => verdicts.ContainsKey(ev.EventId)), "the master stores tab A's events from tab B's upload");

		await WaitUntilAsync(() => SubjectsOf(tabB).Contains("written in tab A"), "tab B's model holds tab A's write");
	}

	/// <summary>Neither tab has a connection: the log alone tells B of A's write.</summary>
	[Test]
	public async Task A_tab_folds_another_tabs_event_with_no_connection()
	{
		var streamId = Guid.NewGuid();
		var store = new SharedBrowserLogTests.SharedTailStore();
		var tabA = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = ClosedPort };
		var tabB = new SynqraTestNode(streamId, builder => ShareLog(builder, store)) { Port = ClosedPort };
		await tabA.Started;
		await tabB.Started;

		tabA.StoreContext.GetCollection<SampleTaskModel>().Add(new SampleTaskModel { Subject = "written in tab A" });

		await WaitUntilAsync(() => SubjectsOf(tabB).Contains("written in tab A"), "tab B's model holds tab A's write");
		await Assert.That(Replication(tabB).FramesSent).IsEqualTo(0);
	}

	// Nothing listens there: the tab's replication never connects.
	ushort ClosedPort => 9;

	/// <summary>A tab's host over the browser's one log: its own event storage and its own connection to the shared store underneath.</summary>
	void ShareLog(Microsoft.Extensions.Hosting.IHostApplicationBuilder builder, SharedBrowserLogTests.SharedTailStore store)
	{
		var tab = store.OpenTab();
		builder.Services.Replace(ServiceDescriptor.Singleton<IAppendStorage<Event, (Guid Stream, Guid Sequence)>>(sp => new BlobEventStorage(tab, sp.GetRequiredService<ISbxSerializerFactory>())));
	}

	/// <summary>Holds the master's first inbound event until the test lets it through; lets every other one through at once.</summary>
	sealed class HoldingGuard : IInboundEventGuard
	{
		public Func<Task>? Hold { get; set; }

		public async ValueTask<string?> RefuseAsync(Event ev, CancellationToken cancellationToken = default)
		{
			var hold = Interlocked.Exchange(ref _taken, 1) == 0 ? Hold : null;
			if (hold is not null)
			{
				await hold();
			}
			return null;
		}

		int _taken;
	}

	List<string?> SubjectsOf(SynqraTestNode node) => node.StoreContext.GetCollection<SampleTaskModel>().Select(task => task.Subject).ToList();

	EventReplicationService Replication(SynqraTestNode node) => node.Host.Services.GetRequiredService<EventReplicationService>();

	async Task<List<Event>> EventsAsync(IEventLog log)
	{
		var events = new List<Event>();
		await foreach (var ev in log.GetAllAsync())
		{
			events.Add(ev);
		}
		return events;
	}

	async Task WaitUntilAsync(Func<bool> condition, string what)
	{
		var sw = Stopwatch.StartNew();
		while (!condition() && (sw.ElapsedMilliseconds < PropagationTimeoutMs || Debugger.IsAttached))
		{
			await Task.Delay(100);
		}
		await Assert.That(condition()).IsTrue().Because($"timed out waiting until {what}");
	}

	async Task WaitForOnlineAsync(SynqraTestNode node)
	{
		var sw = Stopwatch.StartNew();
		while (!node.StoreContext.IsOnline())
		{
			if (sw.ElapsedMilliseconds > PropagationTimeoutMs && !Debugger.IsAttached)
			{
				throw new TimeoutException("Node did not come online within 30s");
			}
			await Task.Delay(100);
		}
	}
}
#endif
