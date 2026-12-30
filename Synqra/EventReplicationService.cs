using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Synqra.AppendStorage;
using Synqra.BinarySerializer;
using System;
using System.Buffers;
using System.Diagnostics;
using System.ComponentModel.DataAnnotations;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synqra;

/// <summary>
/// Client-side service that connect to WS Master
/// </summary>
public class EventReplicationService : BackgroundService, IEventReplicationService
{
	public const int DefaultFrameSize = 8192;

	private readonly IEventLog _storage;
	private readonly EventReplicationState _eventReplicationState;
	private readonly JsonSerializerContext? _jsonSerializerContext;
	private readonly EventReplicationConfig _config;

	private readonly INetworkSerializationService _networkSerializationService;
	private readonly IEventReplicationStateStore? _stateStore;
	private readonly ISbxSerializerFactory? _serializerFactory;
	private readonly bool _foldsSnapshots;

	private SemaphoreSlim _autoResetEvent = new SemaphoreSlim(0, 1);
	private CancellationTokenSource _cts = new CancellationTokenSource();

	volatile bool _isOnline;
	public bool IsOnline
	{
		get => _isOnline;
		private set
		{
			if (_isOnline != value)
			{
				_isOnline = value;
				_isCaughtUp &= value; // an ended connection is caught up no more: the next one catches up again
				StatusChanged?.Invoke();
			}
		}
	}

	volatile bool _isCaughtUp;

	/// <inheritdoc />
	public bool IsCaughtUp => _isCaughtUp;

	volatile bool _reloadRequired;

	/// <inheritdoc />
	public bool ReloadRequired => _reloadRequired;

	// Set when the run halts (docs/replication-version.md): nothing more is applied or sent, and no connection is opened again.
	volatile bool _halted;

	/// <inheritdoc />
	public event Action? StatusChanged;

	// The probe this connection sent after its HELLO: only the CaughtUp that answers it ends the catch-up.
	Guid _catchUpRequest;

	// Guards the pause and the attempt that ReconnectNow cuts short, and the next attempt's due time.
	readonly object _reconnectGate = new object();
	// The pause before the next connect attempt, while one runs.
	CancellationTokenSource? _pause;
	// The connect attempt under way, then the connection it opened, until that connection ends; cancelling it aborts the socket.
	CancellationTokenSource? _attempt;
	// Set by ReconnectNow: the next pause is skipped.
	bool _reconnectAtOnce;
	DateTimeOffset? _nextAttemptAt;
	// Who cut the current connection short, if anyone: its reader's end is then expected, not a failure.
	volatile string? _cutBy;
	// Whether the watchdog already counted this connection's cut toward refusing snapshots.
	volatile bool _cutCounted;
	// Since when the reader waits for a frame (a Stopwatch timestamp), or 0 while it handles one: the catch-up watchdog's clock.
	long _waitingSince;
	// Since when the current attempt waits for its HELLO reply (a Stopwatch timestamp), or 0 once it came: ReconnectNow's clock until then.
	long _attemptSince;
	// Whether this connection's HELLO asked for a snapshot whose end or decline has not arrived yet.
	volatile bool _awaitingSnapshot;
	// Since when this connection's liveness probe waits for an answer (a Stopwatch timestamp), or 0 when none does: any frame answers it.
	long _probeSince;
	// Set when a probe is asked for: the send loop writes it before its next read of the log.
	volatile bool _probeToSend;
	// Completed to wake the watchdog early: a probe asked for outside it is timed from then, not from the watchdog's next look.
	volatile TaskCompletionSource _watchdogNudge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <inheritdoc />
	public DateTimeOffset? NextAttemptAt
	{
		get
		{
			lock (_reconnectGate)
			{
				return _nextAttemptAt;
			}
		}
	}

	/// <inheritdoc />
	public long ConnectionFrames { get; private set; }

	/// <inheritdoc />
	public Guid ServerWatermark => _eventReplicationState.ServerWatermark;

	private Task? _readerTask;
	private ClientWebSocket? _wsConnection;

	// The last event written to the socket this run; the persisted cursor (LastEventIdFromMe) moves only when the master acknowledges one.
	private Guid _lastSentEventId;
	// Its position in the local log once this run has passed it, and its stream: later sends read only what follows.
	private Guid _lastSentSequence;
	private Guid _lastSentStream;
	private volatile IReadOnlyCollection<Guid> _activeStreams = Array.Empty<Guid>();

	/// <inheritdoc />
	public IReadOnlyCollection<Guid> ActiveStreams => _activeStreams;

	/// <inheritdoc />
	public event Action? EventsReceived;

	/// <summary>Event frames this run received from the server, known ones included: what a resumed client was sent again.</summary>
	public long FramesReceived { get; private set; }

	/// <summary>Event frames this run wrote to the server: a client never echoes what the master sent it.</summary>
	public long FramesSent { get; private set; }

	/// <summary>Local log events this run's send loop read to find what to offer: the work a connect costs, counted rather than timed.</summary>
	public long EventsExamined { get; private set; }

	/// <summary>Stream snapshots this run received and stored in the local log (plans/snapshot.md).</summary>
	public long SnapshotsLoaded { get; private set; }

	// The snapshot being received on this connection: its header, then its chunks, until its end.
	SnapshotBegin? _snapshotHeader;
	readonly List<SnapshotChunk> _snapshotChunks = new List<SnapshotChunk>();
	// Set when this run gives up on snapshots and replays instead: a header this build cannot read, a snapshot that broke the
	// protocol (a chunk out of place, counts that do not add up), a second connection lost in the middle of one, or a master that
	// did not take the stream a snapshot request named. Without it a deterministic failure would be asked for again forever.
	bool _snapshotRefused;
	// Connections that ended before a snapshot was in, since the last one stored (a ReconnectNow's cut aside): one is a dropped
	// connection, the second is a pattern.
	int _snapshotsCutShort;
	// Whether this connection's HELLO asked for a snapshot in place of the configured UserDefaultMainStream: it names the stream
	// where the configured kind lets the master choose it, so the master must confirm it took that stream.
	bool _helloNamedStream;
	// Per stream, the watermark of the snapshot the log holds: an event of that stream the master stamped at or before it is in
	// that state already. Another stream's sequences say nothing about it.
	readonly Dictionary<Guid, Guid> _snapshotWatermarks = new Dictionary<Guid, Guid>();

	// Ids the master sent this run: it holds them, so the send loop steps over them instead of echoing them back.
	readonly HashSet<Guid> _heldByMaster = new HashSet<Guid>();

	// The command of each own event this run sent and the master has not answered yet: its verdict names it. Under _skipSet.
	readonly Dictionary<Guid, Guid> _awaitingVerdict = new Dictionary<Guid, Guid>();

	// The local log position of each own event awaiting its verdict: an answer moves the persisted cursor there. Under _skipSet.
	readonly Dictionary<Guid, Guid> _awaitingAt = new Dictionary<Guid, Guid>();

	/// <inheritdoc />
	public event Action<EventVerdict>? EventSettled;

	/// <inheritdoc />
	public Task SubscribeAsync(Guid streamId, CancellationToken ct = default)
		=> SendOperationAsync(new SubscribeRequest { StreamId = streamId }, ct);

	/// <inheritdoc />
	public Task UnsubscribeAsync(Guid streamId, CancellationToken ct = default)
		=> SendOperationAsync(new UnsubscribeRequest { StreamId = streamId }, ct);

	private async Task SendOperationAsync(TransportOperation operation, CancellationToken ct)
	{
		var socket = _wsConnection ?? throw new InvalidOperationException("Not connected — cannot change subscriptions before the replication client has connected.");
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
		await socket.SendOperationAsync(_networkSerializationService, operation, linked.Token);
	}

	public EventReplicationService(
		  IOptions<EventReplicationConfig> options
		, IEventLog storage
		, EventReplicationState eventReplicationState
		, INetworkSerializationService networkSerializationService
		, JsonSerializerContext? jsonSerializerContext = null
		, EventReplicationConfig? config = null
		, IEventReplicationStateStore? stateStore = null
		, ISbxSerializerFactory? serializerFactory = null
		, StreamSnapshotFolding? snapshotFolding = null
		)
	{
		_storage = storage;
		_eventReplicationState = eventReplicationState;
		_networkSerializationService = networkSerializationService;
		_jsonSerializerContext = jsonSerializerContext;
		_config = config ?? options.Value;
		_stateStore = stateStore;
		_serializerFactory = serializerFactory;
		_foldsSnapshots = snapshotFolding is not null;
		if (storage is IPeerAppendStorage shared)
		{
			shared.PeerAppended += RelayPeerAppend;
		}
		if (storage is ISharedAppendStorage sharedLog)
		{
			sharedLog.YieldRequested += YieldAsync;
		}
		_cts.Token.Register(() => _refilled.TrySetResult(false)); // the run ended: no snapshot comes
	}

	/// <summary>
	/// This page let go of the local log for another page's clear, and its run has ended: it stores and sends nothing more. True: the
	/// log was cleared, and this page's copy refuses writes. False: it was kept. Either way the page reloads when convenient.
	/// </summary>
	/// <remarks>
	/// Told once. A listener added after it happened is told at once. A page that reloads over false must not call
	/// <see cref="StartFreshIfLongAsync"/> on that load: two idle pages beside a busy one would ask each other to let go for ever.
	/// </remarks>
	public event Action<bool>? LocalLogReleased
	{
		add
		{
			bool? released;
			lock (_releaseGate)
			{
				_localLogReleased += value;
				released = _released;
			}
			if (released is bool reset)
			{
				value?.Invoke(reset);
			}
		}
		remove
		{
			lock (_releaseGate)
			{
				_localLogReleased -= value;
			}
		}
	}

	readonly object _releaseGate = new object();
	Action<bool>? _localLogReleased;
	bool? _released;

	// A start-fresh that cleared holds the log alone until this run stores the snapshot (true), or cannot (false).
	readonly TaskCompletionSource<bool> _refilled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <summary>How long other pages have to let go of the local log before a clear gives up.</summary>
	internal TimeSpan ReleaseWait { get; set; } = TimeSpan.FromSeconds(1.5);

	/// <summary>How long the master may take to accept a connection before a start-fresh keeps the log.</summary>
	internal TimeSpan ReachWait { get; set; } = TimeSpan.FromSeconds(3);

	/// <summary>How long a start-fresh holds the log alone waiting for the snapshot.</summary>
	internal TimeSpan RefillWait { get; set; } = TimeSpan.FromSeconds(10);

	/// <summary>Whether the master takes a connection now; asked before a fresh start clears anything.</summary>
	internal Func<CancellationToken, Task<bool>> CanReachMasterAsync { get => field ?? TryReachMasterAsync; set; }

	/// <summary>
	/// Another writer of the local log (a second tab of the browser) appended to it: the owner folds it in, as it does what the
	/// master sent. Nothing else tells this tab. Its send loop may offer that event before the master pushes it (the push then
	/// arrives known), and when this tab's copy is the one the master stores, the master pushes it to every socket but this one.
	/// </summary>
	void RelayPeerAppend()
	{
		if (!_ended) // ended: the log may be a new one by now, and nothing of it folds onto what this page holds
		{
			EventsReceived?.Invoke();
		}
	}

	/// <summary>The stream this connection serves; the persisted state is keyed by it.</summary>
	Guid StreamKey => _config.StreamId ?? _config.InitialSubscribeStreamId ?? default;

	/// <summary>
	/// The stream a received event belongs to. The stream is not on the wire: the event's own when a peer set it, else the one
	/// stream this connection is subscribed to, else the configured one.
	/// </summary>
	Guid StreamOf(Event ev)
	{
		var stream = FindStreamOf(ev);
		if (stream == default)
		{
			throw new InvalidOperationException($"EventReplicationService: event {ev.EventId} arrived on a connection subscribed to {_activeStreams.Count} streams and no configured stream; its stream cannot be told.");
		}
		return stream;
	}

	/// <summary>The event's stream as <see cref="StreamOf"/> tells it, or default when it cannot be told.</summary>
	Guid FindStreamOf(Event ev)
	{
		var active = _activeStreams;
		return ev.StreamId != default ? ev.StreamId
			: active.Count == 1 ? active.First()
			: StreamKey;
	}

	/// <summary>
	/// The cursors of the last run describe the local log they were saved with: with that log empty (cleared, or a new
	/// store) they would resume past history this client no longer holds, so only the node id is kept, and the store's are
	/// cleared before this run takes an event.
	/// </summary>
	async Task LoadStateAsync(bool logHoldsEvents)
	{
		if (_stateStore is not null)
		{
			var saved = await _stateStore.LoadAsync(StreamKey, _cts.Token);
			if (saved is not null)
			{
				_eventReplicationState.MyNodeId = saved.MyNodeId;
				if (logHoldsEvents)
				{
					_eventReplicationState.LastEventIdFromMe = saved.LastEventIdFromMe;
					_eventReplicationState.LastSequenceFromMe = saved.LastSequenceFromMe;
					_eventReplicationState.ServerWatermark = saved.ServerWatermark;
				}
				else if (saved.ServerWatermark != default || saved.LastEventIdFromMe != default || saved.LastSequenceFromMe != default)
				{
					await ClearSavedCursorsAsync();
				}
			}
		}
	}

	/// <summary>
	/// Cursors kept over an emptied log (the browser dropped the log but not a state store apart from it) would let the next run resume
	/// past history it never took, once the log holds one event again. So a refused save is tried again until it lands or the run ends.
	/// </summary>
	async Task ClearSavedCursorsAsync()
	{
		var failures = 0;
		while (!_cts.IsCancellationRequested && !await TrySaveStateAsync(_cts.Token))
		{
			await PauseAsync(CalculateBackoff(++failures));
		}
	}

	// Set by a Force Resync: this run has ended, and nothing it receives or sends is stored any more.
	volatile bool _ended;

	// Held by a save of this run, and by a Force Resync from before it clears the cursors until the log is wiped: a save that lands
	// in between, or late, would put cursors over the emptied log.
	readonly SemaphoreSlim _saves = new SemaphoreSlim(1, 1);
	// Set by the first Force Resync asked for: from then on the edits made here are noted until the master answers them.
	volatile bool _resyncAsked;
	// Own events since then: a later try must not wipe one the master has not answered. Under _skipSet.
	readonly HashSet<Guid> _editsSinceResync = new HashSet<Guid>();
	// Own events the master answered this run, taken or refused. An answer may come before Trigger notes the edit. Under _skipSet.
	readonly HashSet<Guid> _answered = new HashSet<Guid>();

	async Task SaveStateAsync()
	{
		await _saves.WaitAsync();
		try
		{
			if (!_ended)
			{
				await TrySaveStateAsync(_cts.Token);
			}
		}
		finally
		{
			_saves.Release();
		}
	}

	/// <summary>False when the store refused the state, which is logged.</summary>
	async Task<bool> TrySaveStateAsync(CancellationToken cancellationToken)
	{
		var saved = true;
		if (_stateStore is not null)
		{
			try
			{
				await _stateStore.SaveAsync(StreamKey, _eventReplicationState, cancellationToken);
			}
			catch (Exception ex) // any store's failure: another tab's write of the same record refuses it, in IndexedDB a JSException
			{
				if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				// Tolerable: the kept state is older than this one, which costs a resend at most; the next save tries again. Where the
				// log is about to be wiped, or is empty, older cursors cost events: those callers do not go on without the save.
				saved = false;
				EmergencyLog.Default.LogWarning(ex, $"EventReplicationService: the replication state of stream {StreamKey} was not saved; the kept one is older.");
			}
		}
		return saved;
	}

	/// <summary>Drops events from the de-duplication sets: received, but never stored.</summary>
	void Forget(IEnumerable<Event> events)
	{
		lock (_skipSet)
		{
			foreach (var ev in events)
			{
				if (_skipSet.Remove(ev.EventId))
				{
					_skipList.Remove(ev.EventId);
				}
				_heldByMaster.Remove(ev.EventId);
			}
		}
	}

	/// <summary>Appends a run the master sent, one stream's stretch at a time: a log's batch is one stream's.</summary>
	async Task AppendArrivedAsync(Event[] events)
	{
		_refilled.TrySetResult(false); // the master replays: a fresh start waits for no snapshot, nor these events for it
		var start = 0;
		for (var i = 1; i <= events.Length; i++)
		{
			if (i == events.Length || events[i].StreamId != events[start].StreamId)
			{
				await _storage.AppendBatchAsync(new ArraySegment<Event>(events, start, i - start), _cts.Token);
				start = i;
			}
		}
	}

	HashSet<Guid> _skipSet = new HashSet<Guid>();
	LinkedList<Guid> _skipList = new LinkedList<Guid>();

	static async Task<byte[]?> ReceiveFullMessageAsync(WebSocket ws, CancellationToken ct)
	{
		var rent = ArrayPool<byte>.Shared.Rent(DefaultFrameSize);
		try
		{
			using var ms = new MemoryStream(DefaultFrameSize);
			while (!ct.IsCancellationRequested)
			{
				var seg = new ArraySegment<byte>(rent);
				var res = await ws.ReceiveAsync(seg, ct);
				if (res.MessageType == WebSocketMessageType.Close)
				{
					return null;
				}

				if (res.Count > 0)
				{
					ms.Write(rent, 0, res.Count);
				}

				if (res.EndOfMessage)
				{
					break;
				}
			}
			return ms.ToArray();
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(rent);
		}
	}

	protected async override Task ExecuteAsync(CancellationToken stoppingToken)
	{
		// A host stop ends the service: it cancels every socket read and wakes the send loop, which then sees the cancellation.
		using var stopping = stoppingToken.Register(() =>
		{
			_cts.Cancel();
			Wake();
		});

		// Seed the by-EventId dedup (_skipSet/_skipList, otherwise only populated as events are
		// received live) from whatever's already durably stored locally. Without this, the server's
		// backlog replay on reconnect (see SynqraReplicationEndpointExtensions.cs) would be echoed
		// straight back to it by the outgoing loop below. This service is transport-only: it never
		// touches a projection — the projection owner brings its stream up to date via the keeper on
		// the EventsReceived signal (and on first use through IProjectionProvider.GetAsync).
		//
		// A log that cannot be listed (a record that cannot be read, a database that did not open) is never cleared nor stepped
		// over: it may hold edits the master never got. The run ends here with the failure chained, the log and the saved cursors
		// as they were; the next start lists it again.
		try
		{
			// The ids alone: a log that indexes them (IndexedDB's tags) is not read at all. Reading and deserializing every
			// event here, beside the projection's own cold fold, held every click for seconds on a large stream (WI 487).
			var ids = _storage is IEventIdIndex index
				? index.EnumerateEventIdsAsync(_cts.Token)
				: _storage.GetAllAsync(from: default, _cts.Token).Select(ev => ev.EventId);
			await foreach (var id in ids)
			{
				lock (_skipSet)
				{
					if (_skipSet.Add(id))
					{
						_skipList.AddLast(id);
					}
				}
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			var failure = new LocalLogCheckException($"EventReplicationService: the local log of stream {StreamKey} could not be listed at start ({ex.GetType().Name}). Nothing was cleared: the log and the saved cursors are kept as they are, and this run has ended.", ex);
			EmergencyLog.Default.LogError(failure, failure.Message); // logged here too: a browser host starts the run and nobody awaits it
			throw failure;
		}

		bool logHoldsEvents;
		lock (_skipSet)
		{
			logHoldsEvents = _skipSet.Count > 0;
		}
		await LoadStateAsync(logHoldsEvents); // the cursor of the last run: HELLO asks for the delta, not the stream
		if (logHoldsEvents)
		{
			await ResumeAfterStoredSnapshotAsync();
		}
		_lastSentEventId = _eventReplicationState.LastEventIdFromMe; // this run offers everything the master has not acknowledged

		// One pass per connection. A reader that fails or a socket that closes ends the pass; the next one resumes from the
		// persisted cursor and offers again what the master has not acknowledged. The service stops only with the host.
		for (var failures = 0; !_cts.IsCancellationRequested && !_halted; )
		{
			var (wsConnection, cut) = await ConnectAsync();
			using var abortOnCut = cut.Token.Register(wsConnection.Abort); // a cut connection ends at once: its reader and sends fail, the pass ends
			EmergencyLog.Default.Stage($"replication: connected (cursor {_eventReplicationState.ServerWatermark}, log ids {_skipList.Count})");
			var connectedAt = Stopwatch.StartNew();
			// Everything after the acknowledged event is offered again, read from its place in the log: re-reading the log from its
			// start on every connection cost a large browser log seconds of IndexedDB beside the page's own fold.
			_lastSentEventId = _eventReplicationState.LastEventIdFromMe;
			_lastSentSequence = _eventReplicationState.LastSequenceFromMe;
			ConnectionFrames = 0;
			_catchUpRequest = Guid.CreateVersion7();
			Volatile.Write(ref _probeSince, 0);
			_probeToSend = false;
			_snapshotHeader = null; // a snapshot cut short with its connection is asked for again by the next one
			_snapshotChunks.Clear();
			// Whether the master's version lets this run go on: nothing but the HELLO is sent before it is known.
			var versionChecked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			// Whether the master subscribed this connection to the stream its HELLO named: no event is sent before it is known.
			var streamConfirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			// The events read and not yet stored (Accept, StoreArrivedAsync): the new ones, the furthest resume point and the frame count.
			var arrived = new List<Event>();
			var arrivedWatermark = default(Guid);
			var arrivedFrames = 0;
			var acknowledged = false; // an acknowledgement moved the cursor since the state was last saved

			async Task Reader()
			{
				#region HELLO
				var magicBytes = await ReceiveWatchedAsync(wsConnection);
				Volatile.Write(ref _attemptSince, 0);
				if (magicBytes == null || magicBytes.Length == 0)
				{
					IsOnline = false;
					HaltWhenRefused(wsConnection);
					return;
				}
				if (magicBytes.Length < 8)
				{
					var sb = new System.Text.StringBuilder();
					new HexDumpWriter().HexDump(magicBytes, s => sb.Append(s), c => sb.Append(c));
					throw new Exception($"Protocol Negotiation Failed! Received {magicBytes.Length} bytes instead of 8 or more. {Environment.NewLine}{sb}");
				}
				var magic = BitConverter.ToUInt64(magicBytes);
				if (magic != _networkSerializationService.Magic)
				{
					throw new Exception($"Protocol Negotiation Failed! Received Magic {magic:X16} instead of {_networkSerializationService.Magic:X16}.");
				}
				var agreed = CheckMaster(magicBytes);
				versionChecked.TrySetResult(agreed);
				if (agreed)
				{
					IsOnline = true; // the master registers the socket before answering HELLO, so from here on broadcasts include this node
					EmergencyLog.Default.Stage("replication: online");
				}
				#endregion
				while (agreed && !_cts.IsCancellationRequested)
				{
					var receiving = ReceiveWatchedAsync(wsConnection);
					if (!receiving.IsCompleted || arrivedFrames >= Math.Max(1, _config.ReceivedRunLimit))
					{
						await StoreArrivedAsync(); // nothing more is buffered: what came is stored while the next frame is awaited
						if (acknowledged)
						{
							acknowledged = false;
							await SaveStateAsync(); // once per run of acknowledgements, not per acknowledgement
						}
					}
					var bytes = await receiving;
					if (bytes == null || bytes.Length == 0)
					{
						await StoreArrivedAsync();
						IsOnline = false;
						HaltWhenRefused(wsConnection);
						break;
					}
					var operation = ReadOperation(bytes);
					if (operation is not EventEnvelope)
					{
						await StoreArrivedAsync(); // operations are handled in the order they came: an ack, a snapshot or CaughtUp follows the events before it
					}
					if (operation is null)
					{
						break; // halted at a frame this build cannot read
					}
					switch (operation)
					{
						case SubscriptionState state:
							// Master's authoritative snapshot of the streams this connection is now
							// subscribed to. Lets the client detect an unexpected default and drive its
							// own UI off the confirmed set. Sent after HELLO and every sub/unsub.
							_activeStreams = state.Streams as IReadOnlyCollection<Guid> ?? state.Streams.ToArray();
							ConfirmNamedStream(state);
							streamConfirmed.TrySetResult(ConfirmConfiguredStream(state));
							break;
						case EventEnvelope envelope:
							Accept(envelope);
							break;
						case EventAccepted accepted:
							// Acks arrive in the order the events were sent, so the latest one is the cursor.
							Acknowledge(accepted.EventId);
							acknowledged = true; // saved once nothing more is buffered
							Settle(accepted.EventId, null);
							break;
						case SnapshotBegin begin:
							ReceiveSnapshotBegin(begin);
							break;
						case SnapshotChunk chunk:
							ReceiveSnapshotChunk(chunk);
							break;
						case SnapshotEnd end:
							await StoreSnapshotAsync(end);
							break;
						case CaughtUp caughtUp:
							ReceiveCaughtUp(caughtUp);
							break;
						case SnapshotDeclined declined:
							// Whatever part of a snapshot came is dropped: the backlog that follows is the whole stream.
							_snapshotHeader = null;
							_snapshotChunks.Clear();
							_awaitingSnapshot = false;
							EmergencyLog.Default.Stage($"replication: snapshot of {declined.StreamId} declined ({declined.Reason}); the backlog follows");
							break;
						case EventRejected rejected:
							// Refused for good: the cursor moves past it like on an ack, so it is not offered on every connect. Its local effect
							// stays: the client's log holds only events, never a correction of its own; listeners hear the refusal and say so.
							EmergencyLog.Default.LogWarning($"EventReplicationService: the master refused event {rejected.EventId}: {rejected.Reason}");
							Acknowledge(rejected.EventId);
							acknowledged = true;
							Settle(rejected.EventId, rejected.Reason);
							break;
						default:
							EmergencyLog.Default.LogWarning($"EventReplicationService: ignoring a transport operation this build does not know: {operation?.GetType()}."); // a newer master; the stream goes on
							break;
					}
				}
			}
			var reader = ObserveAsync(Reader(), wsConnection);
			// The send loop ends this connection once it sees the reader complete, so it is woken only after: a wake from inside the
			// reader came before the task completed, and the loop could find it still running, take another pass and wait for a wake
			// that never came (a cold client writes nothing), never reconnecting.
			_ = reader.ContinueWith(_ => Wake(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			_readerTask = reader;
			var watchdog = WatchConnectionAsync(cut);

			// A known id (own, or resent as backlog) is not appended again: the local log keeps one record per event. The
			// resume point on the envelope is the cursor; it only ever moves forward, and it is persisted as it moves, after the
			// event is in the local log. The frame's own sequence caps it here as well: a master from before per-frame resume
			// points sends the tail on every backlog frame, and a run ending mid-replay would resume past what it never got.
			// An event is accepted as it is read and stored with the run that arrived with it (StoreArrivedAsync).
			void Accept(EventEnvelope envelope)
			{
				FramesReceived++;
				ConnectionFrames++;
				if (FramesReceived <= 3 || FramesReceived % 100 == 0)
				{
					EmergencyLog.Default.Stage($"replication: frame {FramesReceived} ({envelope.Event.GetType().Name} {envelope.Event.EventId})");
				}
				var ev = envelope.Event;
				var sequence = ev.SequenceId; // the master's stamp, read before the local log stamps its own
				var resumePoint = sequence != default && sequence.CompareBigEndian(envelope.Watermark) < 0 ? sequence : envelope.Watermark;
				// Covered by the snapshot the log holds for its stream: a live push of an event committed before the cut can arrive after
				// the newer backlog, and applying it then would put an older value back over a newer one.
				var covered = sequence != default
					&& _snapshotWatermarks.TryGetValue(FindStreamOf(ev), out var cutAt)
					&& sequence.CompareBigEndian(cutAt) <= 0;
				bool known;
				lock (_skipSet)
				{
					var added = _skipSet.Add(ev.EventId);
					if (added)
					{
						_skipList.AddLast(ev.EventId);
					}
					known = !added || covered;
					_heldByMaster.Add(ev.EventId);
				}
				if (!known)
				{
					ev.StreamId = StreamOf(ev);
					arrived.Add(ev);
				}
				if (resumePoint.CompareBigEndian(arrivedWatermark) > 0)
				{
					arrivedWatermark = resumePoint;
				}
				arrivedFrames++;
			}

			// The run accepted since the last store, in one append (one IndexedDB transaction): an append, a cursor save and a send pass
			// per event held a backlog to ~140 events a second (WI 525: a 50k-event backlog took six minutes). Stored once the socket
			// has nothing more buffered, before any other operation is handled, at ReceivedRunLimit events, and when the connection ends.
			async Task StoreArrivedAsync()
			{
				if (arrivedFrames > 0)
				{
					var events = arrived.ToArray();
					var watermark = arrivedWatermark;
					arrived.Clear();
					arrivedFrames = 0;
					if (events.Length > 0 && !_ended)
					{
						try
						{
							await AppendArrivedAsync(events); // the local log stamps its own arrival order over the server's sequence
						}
						catch
						{
							// Not stored, so not known: the next connection is sent them again and must take them. Left in the skip set they
							// were stepped over for good (a failed frame's event was lost; the reconnect test caught it once runs held two).
							Forget(events);
							throw;
						}
						if (EmergencyLog.Default.IsEnabled(LogLevel.Information)) // the message is built per call; off, nothing is
						{
							foreach (var ev in events)
							{
								EmergencyLog.Default.LogInformation($"{GetHashCode():X4} <<< {ev}");
							}
						}
					}
					if (watermark.CompareBigEndian(_eventReplicationState.ServerWatermark) > 0)
					{
						_eventReplicationState.ServerWatermark = watermark;
						await SaveStateAsync();
					}
					if (events.Length > 0)
					{
						EventsReceived?.Invoke(); // the owner folds the delta in through the keeper
					}
					// The send loop steps over them and saves the cursor past them in this run: the held set dies with the run, so a page
					// that wrote nothing sent everything it received back on its next load (pr1246: 5326 events, a 23 s warm load).
					Wake();
				}
			}

			#region HELLO
			{
				// 8 bytes magic + 16 bytes ServerWatermark (Guid.Empty = "send me everything") + the
				// HELLO "ws-method": byte[24] kind, and for Hello_SubscribeTo the next 16 bytes are the
				// stream id (total 41 bytes). See SynqraReplicationEndpointExtensions.cs for the server side.
				var helloKind = ChooseHelloKind();
				_helloNamedStream = helloKind == ReplicationHelloKind.SubscribeToSnapshot && _config.HelloKind == ReplicationHelloKind.UserDefaultMainStream;
				_awaitingSnapshot = helloKind == ReplicationHelloKind.SubscribeToSnapshot;
				var isSubscribeTo = helloKind is ReplicationHelloKind.SubscribeTo or ReplicationHelloKind.SubscribeToSnapshot;
				var helloSize = isSubscribeTo ? 41 : 25;
				var buffer = ArrayPool<byte>.Shared.Rent(helloSize);
				try
				{
					BitConverter.TryWriteBytes(buffer, _networkSerializationService.Magic);
					_eventReplicationState.ServerWatermark.TryWriteBytes(buffer.AsSpan(8, 16));
					buffer[24] = (byte)helloKind;
					if (isSubscribeTo)
					{
						(_config.InitialSubscribeStreamId ?? (StreamKey != default ? StreamKey : throw new InvalidOperationException("HelloKind SubscribeTo requires InitialSubscribeStreamId."))).TryWriteBytes(buffer.AsSpan(25, 16));
					}
					await wsConnection.SendAsync(new ArraySegment<byte>(buffer, 0, helloSize), WebSocketMessageType.Binary, endOfMessage: true, _cts.Token);
				}
				catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && cut.IsCancellationRequested && !_cts.IsCancellationRequested)
				{
					// The socket broke (or was cut) before the master heard us: the reader sees it too and ends this connection.
					EmergencyLog.Default.Log(_cutBy is null ? LogLevel.Error : LogLevel.Information, ex, $"EventReplicationService: the HELLO could not be sent{CutNote}; reconnecting.");
				}
				finally
				{
					ArrayPool<byte>.Shared.Return(buffer);
				}
			}
			#endregion
			EmergencyLog.Default.Stage($"replication: HELLO sent ({ChooseHelloKind()})");
			// Nothing more is sent before the master's version is checked: a master on other schemas would misread it.
			await Task.WhenAny(versionChecked.Task, reader);
			if (versionChecked.Task.IsCompletedSuccessfully && versionChecked.Task.Result)
			{
				try
				{
					// Read by the master after the catch-up, so its answer marks the end of it. Sent before the send loop starts: a socket takes one send at a time.
					await wsConnection.SendOperationAsync(_networkSerializationService, new CatchUpRequest { RequestId = _catchUpRequest }, _cts.Token);
				}
				catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && cut.IsCancellationRequested && !_cts.IsCancellationRequested)
				{
					// The socket broke (or was cut) under the probe: the reader sees it too and ends this connection.
					EmergencyLog.Default.Log(_cutBy is null ? LogLevel.Error : LogLevel.Information, ex, $"EventReplicationService: the catch-up probe could not be sent{CutNote}; reconnecting.");
				}
				await Task.WhenAny(streamConfirmed.Task, reader); // a master that did not take the named stream would file this client's events under another
				Wake(); // whatever the last run left unacknowledged goes now, not at the next local write
			}

			try
			{
				while (!reader.IsCompleted && !_halted)
				{
					await _autoResetEvent.WaitAsync();
					if (EmergencyLog.Default.IsEnabled(LogLevel.Information)) // the message is built per call; off, nothing is
					{
						EmergencyLog.Default.LogInformation($"{GetHashCode():X4} >>> <TRIGGERED LOOP>");
					}
					if (_cts.IsCancellationRequested || reader.IsCompleted || _halted)
					{
						break;
					}
					if (_probeToSend)
					{
						_probeToSend = false;
						// Answered with a CaughtUp of another id, which the reader steps over: any frame tells the watchdog the master is there.
						await wsConnection.SendOperationAsync(_networkSerializationService, new CatchUpRequest { RequestId = Guid.CreateVersion7() }, _cts.Token);
					}
					// get new events from storage and send them to server
					// A fresh read per trigger: a storage's enumeration ends once it runs dry (IndexedDb stops at an empty
					// page), so one enumerator kept across triggers sent nothing after the first drain. A full read, skipping
					// up to the last sent id, as the keeper does: `from` is not a uniform range bound across backends.
					// The first read of a run is a full one, walking to the last acknowledged id; once this run knows where that is in
					// the log, a trigger reads only what follows, as the keeper does (a full read per local write cost seconds, WI 487).
					var sent = _lastSentEventId;
					var sendingStream = StreamKey != default ? StreamKey : _lastSentStream; // a client's log holds the one stream it serves
					var incremental = _lastSentSequence != default && sendingStream != default;
					var reached = sent == default || incremental;
					var pending = incremental
						? _storage.ReadStreamAsync(sendingStream, _lastSentSequence, _cts.Token)
						: _storage.GetAllAsync(from: default, _cts.Token);
					await foreach (var ev in pending)
					{
						EventsExamined++;
						if (!reached)
						{
							reached = ev.EventId == sent;
							if (reached)
							{
								Passed(ev);
							}
							continue;
						}
						bool held;
						lock (_skipSet)
						{
							held = _heldByMaster.Contains(ev.EventId) || ev is StreamSnapshotEvent; // a snapshot is this client's own record of what the master sent
						}
						if (held)
						{
							// The master sent it, so it has it: stepped over, never echoed. With nothing of ours awaiting an ack the
							// persisted cursor moves too, so the next run does not walk (or send) it again.
							if (_lastSentEventId == _eventReplicationState.LastEventIdFromMe)
							{
								_eventReplicationState.LastEventIdFromMe = ev.EventId;
								_eventReplicationState.LastSequenceFromMe = ev.SequenceId;
							}
							_lastSentEventId = ev.EventId;
							Passed(ev);
							continue;
						}
						// Single-stream connection: skip events belonging to any other stream that shares this
						// local multitenant store (e.g. the primary stream's events when this connection only
						// replicates a "/tracking" sub-stream). The outbound cursor still advances past them so
						// they are never re-examined, and they are never sent to — and mis-stamped by — the
						// stream-scoped master endpoint. StreamId is set locally even though it is off the wire.
						if (_config.StreamId is Guid onlyStream && ev.StreamId != onlyStream)
						{
							_lastSentEventId = ev.EventId;
							Passed(ev);
							continue;
						}
						lock (_skipSet)
						{
							if (_skipSet.Add(ev.EventId))
							{
								_skipList.AddLast(ev.EventId);
							}
						}
						// await _connection.InvokeAsync("EventEnvelope", ev);

						var inv = new EventEnvelope() { Event = ev };

						var pool = ArrayPool<byte>.Shared;
						var bytes = pool.Rent(DefaultFrameSize);
						try
						{
							if (EmergencyLog.Default.IsEnabled(LogLevel.Information)) // the message is built per call; off, nothing is
							{
								EmergencyLog.Default.LogInformation($"{GetHashCode():X4} >>> {ev}");
							}
							lock (_skipSet)
							{
								_awaitingVerdict[ev.EventId] = ev.CommandId; // before the send: the master may answer before the send returns
								_awaitingAt[ev.EventId] = ev.SequenceId;
							}
							await wsConnection.SendOperationAsync(_networkSerializationService, inv, bytes, _cts.Token);
						}
						finally
						{
							pool.Return(bytes);
						}

						FramesSent++;
						_lastSentEventId = ev.EventId; // written, not yet acknowledged: the master's EventAccepted moves the persisted cursor
						Passed(ev);
					}
					if (!reached)
					{
						// The cursor names an event this log does not hold (a log cleared or rebuilt under a kept state): walking for
						// it would never send again. Start over from the top; what the master already holds is stepped over above.
						EmergencyLog.Default.LogWarning($"EventReplicationService: outbound cursor {sent} is not in the local log; offering the log from its start.");
						_lastSentEventId = default;
						_lastSentSequence = default;
						Wake();
					}
					await SaveStateAsync();
					if (EmergencyLog.Default.IsEnabled(LogLevel.Information)) // the message is built per call; off, nothing is
					{
						EmergencyLog.Default.LogInformation($"{GetHashCode():X4} >>> </LOOP>");
					}

					// get events from server and apply them locally
				}
			}
			catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && cut.IsCancellationRequested && !_cts.IsCancellationRequested)
			{
				// The socket broke (or was cut) under a send: this pass is over, the next connection sends it again.
				EmergencyLog.Default.Log(_cutBy is null ? LogLevel.Error : LogLevel.Information, ex, $"EventReplicationService: a send failed{CutNote}; reconnecting.");
			}
			IsOnline = false;
			cut.Cancel(); // ends the watchdog
			wsConnection.Abort();
			wsConnection.Dispose();
			await reader; // it logged its own failure
			await watchdog;
			if (_snapshotHeader is not null && _cutBy != nameof(ReconnectNow) && !_cutCounted && ++_snapshotsCutShort >= 2)
			{
				_snapshotRefused = true; // the second connection lost mid-snapshot: this run replays; a user's reconnect is no such pattern
			}
			CloseAttempt(cut);
			_refilled.TrySetResult(false); // the connection ended before a snapshot
			failures = connectedAt.Elapsed > TimeSpan.FromSeconds(30) ? 0 : failures + 1; // a connection that held a while was not the problem
			if (!_cts.IsCancellationRequested && !_halted)
			{
				await PauseAsync(CalculateBackoff(failures));
			}
		}
	}

	/*
	public async Task StopAsync(CancellationToken cancellationToken)
	{
		await _cts.CancelAsync();
		_autoResetEvent.Set();
		// _ = _connection?.StopAsync();
		if (_connection != null && _connection.State == WebSocketState.Open)
		{
			await _connection.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
		}
		if (_readerTask != null)
		{
			await _readerTask.WaitAsync(cancellationToken);
		}
		if (_writerTask != null)
		{
			await _writerTask.WaitAsync(cancellationToken);
		}
		// return Task.CompletedTask;
	}
	*/

	public void Trigger(Command command, IReadOnlyList<Event> events)
	{
		if (_resyncAsked)
		{
			lock (_skipSet)
			{
				_editsSinceResync.UnionWith(events.Where(ev => _config.StreamId is not Guid only || ev.StreamId == only).Select(ev => ev.EventId)); // another stream's are never sent
			}
		}
		Wake();
	}

	/// <summary>
	/// Checks the master's HELLO reply (docs/replication-version.md): whether this run may read its frames and send it its own.
	/// Schemas that disagree, a reply this build cannot read, or a master that names no version halt the run; another build with
	/// agreeing schemas asks for a reload and goes on.
	/// </summary>
	bool CheckMaster(byte[] reply)
	{
		if (reply.Length == 8)
		{
			Halt("the master names no version: it runs a build from before the version reply, older than this client", null);
		}
		else
		{
			string? build = null;
			IReadOnlyList<string>? conflicts = null;
			try
			{
				var pos = 8;
				var length = ReadVarint(reply, ref pos);
				build = System.Text.Encoding.UTF8.GetString(reply, pos, length);
				var record = reply.AsSpan(pos + length);
				conflicts = record.Length > 0 ? _networkSerializationService.FindSchemaConflicts(record) : [];
			}
			catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException)
			{
				Halt("the master's version reply cannot be read by this build", ex);
			}
			if (conflicts is { Count: > 0 })
			{
				Halt($"the master's schemas disagree with this build's: {string.Join("; ", conflicts)}", null);
			}
			else if (conflicts is not null && !string.IsNullOrEmpty(build) && !string.IsNullOrEmpty(_config.Build) && build != _config.Build)
			{
				RequireReload($"the master runs build {build}, this client {_config.Build}; its schemas agree, so replication goes on until the host reloads");
			}
			else
			{
				EmergencyLog.Default.Stage($"replication: the master's version agrees (build {build})");
			}
		}
		return !_halted;
	}

	/// <summary>The frame as a transport operation, or null once a frame this build cannot read has halted the run: the same bytes fail on every connect, and skipping them would change the graph.</summary>
	TransportOperation? ReadOperation(byte[] bytes)
	{
		TransportOperation? operation = null;
		try
		{
			operation = _networkSerializationService.Deserialize<TransportOperation>(bytes);
		}
		catch (Exception ex)
		{
			// Any failure to deserialize: this build cannot read the frame (a type only the master maps, say), whatever the cause.
			Halt($"frame {FramesReceived + 1} ({bytes.Length} bytes) cannot be read by this build", ex);
		}
		return operation;
	}

	// Ends the run for good: nothing more is applied or sent and no connection is opened again; the host reloads onto the master's build.
	void Halt(string reason, Exception? cause, string remedy = "a reload onto the master's build is required")
	{
		_halted = true;
		EmergencyLog.Default.LogWarning(cause, $"EventReplicationService: halted, {reason}.");
		RequireReload(reason, remedy);
	}

	// A master that serves this connection as another stream: a build changes nothing there, the host starts over as whoever the master takes it for.
	string StartOver => "the host must start over: the master serves this connection as another stream";

	void RequireReload(string reason, string remedy = "a reload onto the master's build is required")
	{
		if (!_reloadRequired)
		{
			_reloadRequired = true;
			EmergencyLog.Default.LogWarning($"EventReplicationService: {remedy}: {reason}.");
			StatusChanged?.Invoke();
		}
	}

	int ReadVarint(byte[] buffer, ref int pos)
	{
		var value = 0;
		var shift = 0;
		byte b;
		do
		{
			b = buffer[pos++];
			value |= (b & 0x7F) << shift;
			shift += 7;
		}
		while ((b & 0x80) != 0);
		return value;
	}

	/// <summary>
	/// The HELLO kind this connection announces: the configured one, or a snapshot request when this client is fully cold (no
	/// watermark, nothing in its log), knows its stream, has a projection that folds one (<see cref="StreamSnapshotFolding"/>), and
	/// has not given up on snapshots this run.
	/// </summary>
	ReplicationHelloKind ChooseHelloKind()
	{
		bool logEmpty;
		lock (_skipSet)
		{
			logEmpty = _skipSet.Count == 0;
		}
		var cold = logEmpty && _eventReplicationState.ServerWatermark == default;
		return cold && TakesSnapshots && !_snapshotRefused
			? ReplicationHelloKind.SubscribeToSnapshot
			: _config.HelloKind;
	}

	/// <summary>
	/// A log that starts with a snapshot holds the stream's state up to its watermark and none of the events before it, so the
	/// watermark is the floor of this client's resume point, and an event stamped at or before it is never applied again. A host
	/// that keeps no replication state (or lost it) would otherwise be sent the whole history and fold it over the snapshot.
	/// </summary>
	async Task ResumeAfterStoredSnapshotAsync()
	{
		var first = StreamKey != default
			? _storage.ReadStreamAsync(StreamKey, default, _cts.Token)
			: _storage.GetAllAsync(from: default, _cts.Token);
		await foreach (var ev in first)
		{
			if (ev is StreamSnapshotEvent snapshot)
			{
				_snapshotWatermarks[snapshot.Header.StreamId] = snapshot.Header.Watermark;
				if (snapshot.Header.Watermark.CompareBigEndian(_eventReplicationState.ServerWatermark) > 0)
				{
					_eventReplicationState.ServerWatermark = snapshot.Header.Watermark;
				}
			}
			break; // a snapshot is only ever the first record
		}
	}

	/// <summary>
	/// A HELLO that asked for a snapshot in place of UserDefaultMainStream named the stream itself; the master subscribes it only
	/// when that stream is one the connection may read. When it took another (or none), the snapshot request changed what this
	/// client gets: it reconnects with the configured kind and replays, as it did before snapshots.
	/// </summary>
	void ConfirmNamedStream(SubscriptionState state)
	{
		if (_helloNamedStream)
		{
			_helloNamedStream = false;
			if (!state.Streams.Contains(StreamKey))
			{
				_snapshotRefused = true;
				throw new InvalidOperationException($"EventReplicationService: the master did not subscribe this connection to stream {StreamKey}, which its snapshot request named; reconnecting with {_config.HelloKind}.");
			}
		}
	}

	// The configured HELLO names a stream (SubscribeTo, SubscribeToSnapshot), unlike a snapshot request sent in place of UserDefaultMainStream.
	bool NamesStream => _config.HelloKind is ReplicationHelloKind.SubscribeTo or ReplicationHelloKind.SubscribeToSnapshot;

	Guid NamedStream => _config.InitialSubscribeStreamId ?? StreamKey;

	/// <summary>
	/// The first answer to a HELLO that names a stream by configuration: a master that did not subscribe the connection to it
	/// reads this client's events as another stream's, so the run halts with its unsent events and its send position as they are.
	/// </summary>
	bool ConfirmConfiguredStream(SubscriptionState state)
	{
		var confirmed = !NamesStream || state.Streams.Contains(NamedStream);
		if (!confirmed)
		{
			Halt($"the master did not subscribe this connection to stream {NamedStream}, which its HELLO named", null, StartOver);
		}
		return confirmed;
	}

	/// <summary>A master that closed the connection as a policy violation refused the stream its HELLO named: connecting again would be refused again.</summary>
	void HaltWhenRefused(WebSocket connection)
	{
		if (connection.CloseStatus == WebSocketCloseStatus.PolicyViolation)
		{
			if (NamesStream)
			{
				Halt($"the master refused stream {NamedStream}, which this connection's HELLO named ({connection.CloseStatusDescription})", null, StartOver);
			}
			else if (_helloNamedStream)
			{
				_helloNamedStream = false;
				_snapshotRefused = true; // the snapshot request named the stream; the next connection asks with the configured kind
			}
		}
	}

	/// <summary>
	/// A snapshot starts. Its header is checked at once: a schema this build cannot read would be stored and then refused on every
	/// load, so the connection ends instead and the next one replays the stream.
	/// </summary>
	void ReceiveSnapshotBegin(SnapshotBegin begin)
	{
		if (_serializerFactory is not null)
		{
			try
			{
				new SnapshotSchema(_serializerFactory).CreateReader(begin);
			}
			catch (SnapshotSchemaRefusedException refused)
			{
				_snapshotRefused = true;
				throw new InvalidOperationException($"EventReplicationService: snapshot {begin.SnapshotId} of stream {begin.StreamId} cannot be read by this build ({refused.Message}); reconnecting to replay the stream.", refused);
			}
		}
		_snapshotHeader = begin;
		_snapshotChunks.Clear();
		EmergencyLog.Default.Stage($"replication: snapshot {begin.SnapshotId} of {begin.StreamId} at {begin.Watermark} begins");
	}

	void ReceiveSnapshotChunk(SnapshotChunk chunk)
	{
		if (_snapshotHeader?.SnapshotId != chunk.SnapshotId || chunk.Index != _snapshotChunks.Count)
		{
			_snapshotRefused = true; // a broken snapshot is broken again on the next connection: this run replays
			throw new InvalidOperationException($"EventReplicationService: snapshot chunk {chunk.SnapshotId} #{chunk.Index} arrived out of place (expected #{_snapshotChunks.Count} of {_snapshotHeader?.SnapshotId}); reconnecting.");
		}
		_snapshotChunks.Add(chunk);
	}

	/// <summary>
	/// The snapshot is complete: kept as the first record of the local log, then its watermark becomes the resume point, so a
	/// load never resumes past a state it does not hold. One that came incomplete ends the connection; the next replays.
	/// </summary>
	async Task StoreSnapshotAsync(SnapshotEnd end)
	{
		var header = _snapshotHeader;
		var records = _snapshotChunks.Sum(x => x.Count);
		if (header is null || header.SnapshotId != end.SnapshotId || _snapshotChunks.Count != end.ChunkCount || records != end.RecordCount)
		{
			_snapshotRefused = true; // a broken snapshot is broken again on the next connection: this run replays
			throw new InvalidOperationException($"EventReplicationService: snapshot {end.SnapshotId} ended with {_snapshotChunks.Count} of {end.ChunkCount} chunks and {records} of {end.RecordCount} records; reconnecting.");
		}
		var snapshot = new StreamSnapshotEvent
		{
			EventId = end.SnapshotId,
			CommandId = end.SnapshotId,
			StreamId = header.StreamId,
			Header = header,
			Chunks = _snapshotChunks.ToList(),
		};
		_snapshotHeader = null;
		_snapshotChunks.Clear();
		lock (_skipSet)
		{
			if (_skipSet.Add(snapshot.EventId))
			{
				_skipList.AddLast(snapshot.EventId);
			}
			_heldByMaster.Add(snapshot.EventId);
		}
		if (!_ended)
		{
			await _storage.AppendAsync(snapshot);
			_refilled.TrySetResult(true); // the cleared log's first record: the other pages may have it again
		}
		if (end.Watermark.CompareBigEndian(_eventReplicationState.ServerWatermark) > 0)
		{
			_eventReplicationState.ServerWatermark = end.Watermark;
			await SaveStateAsync();
		}
		_snapshotWatermarks[header.StreamId] = end.Watermark;
		_awaitingSnapshot = false;
		_snapshotsCutShort = 0; // a snapshot came in: the cuts before it were no pattern
		SnapshotsLoaded++;
		EmergencyLog.Default.Stage($"replication: snapshot {end.SnapshotId} stored, {end.RecordCount} records in {end.ChunkCount} chunks; the backlog after {end.Watermark} follows");
		EventsReceived?.Invoke(); // the owner folds it in through the keeper
		Wake();
	}

	/// <summary>The master has sent what it held for this connection: what follows is live. An answer to an earlier connection's probe is not.</summary>
	void ReceiveCaughtUp(CaughtUp caughtUp)
	{
		if (caughtUp.RequestId == _catchUpRequest && !_isCaughtUp)
		{
			lock (_reconnectGate)
			{
				_reconnectAtOnce = false; // a ReconnectNow is answered: a later disconnect waits its pause as usual
			}
			_isCaughtUp = true;
			_refilled.TrySetResult(false); // caught up, no snapshot came
			EmergencyLog.Default.Stage($"replication: caught up after {ConnectionFrames} frames");
			StatusChanged?.Invoke();
		}
	}

	/// <summary>Tells listeners the master's answer to an own event. A listener's failure is logged, never the reader's end.</summary>
	void Settle(Guid eventId, string? refusal)
	{
		Guid commandId;
		lock (_skipSet)
		{
			_awaitingVerdict.Remove(eventId, out commandId);
		}
		try
		{
			EventSettled?.Invoke(new EventVerdict(eventId, commandId, refusal));
		}
		catch (Exception ex)
		{
			// Any listener's code may throw; the reader serves every other event, so a listener's failure is logged and stops here.
			EmergencyLog.Default.LogError(ex, $"EventReplicationService: a listener failed on the verdict for event {eventId}; replication goes on.");
		}
	}

	/// <summary>The master answered an own event: the persisted cursor moves to it and to its place in the log.</summary>
	void Acknowledge(Guid eventId)
	{
		Guid sequence;
		lock (_skipSet)
		{
			_awaitingAt.Remove(eventId, out sequence);
			_answered.Add(eventId);
			_nextAnswer.TrySetResult();
			_nextAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		}
		_eventReplicationState.LastEventIdFromMe = eventId;
		_eventReplicationState.LastSequenceFromMe = sequence; // empty for an answer this run did not send: the next connection walks the log
	}

	/// <summary>Remembers where the send loop is in the local log, so its next read starts there.</summary>
	void Passed(Event ev)
	{
		_lastSentSequence = ev.SequenceId;
		_lastSentStream = ev.StreamId;
	}

	/// <summary>Wakes the send loop.</summary>
	void Wake()
	{
		// Already signaled is the common case (one trigger per command); a thrown-and-caught exception for each
		// is costly on the browser, so the signal is checked first and the catch covers only a concurrent race.
		if (_autoResetEvent.CurrentCount == 0)
		{
			try
			{
				_autoResetEvent.Release();
			}
			catch (SemaphoreFullException)
			{
				// a concurrent trigger signaled first; the loop runs once for both
			}
		}
	}

	/// <summary>
	/// Opens the socket, retrying with a growing pause while the master cannot be reached; only the host's stop ends the wait.
	/// Returns it with the attempt that opened it: cancelling that cuts the connection.
	/// </summary>
	async Task<(ClientWebSocket Socket, CancellationTokenSource Cut)> ConnectAsync()
	{
		(ClientWebSocket Socket, CancellationTokenSource Cut)? connected = null;
		for (var attempt = 0; connected is null; attempt++)
		{
			var socket = new ClientWebSocket();
			_config.ConfigureSocket?.Invoke(socket.Options);
			var cut = OpenAttempt();
			if (_config.ConnectTimeout > TimeSpan.Zero)
			{
				cut.CancelAfter(_config.ConnectTimeout); // a proxy holding the upgrade of a master still starting
			}
			try
			{
				await socket.ConnectAsync(_config.ResolveEndpointUri().AddVersionQuery(), cut.Token);
				cut.CancelAfter(Timeout.InfiniteTimeSpan); // the connection lives until it is cut
				_wsConnection = socket;
				_networkSerializationService.Reinitialize();
				// Not online yet: that is declared only after the HELLO handshake completes,
				// when the master is guaranteed to have registered this node for broadcasts.
				connected = (socket, cut);
			}
			catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException || ex is OperationCanceledException && !_cts.IsCancellationRequested)
			{
				var timedOut = ex is OperationCanceledException && _cutBy is null && cut.IsCancellationRequested;
				socket.Dispose();
				CloseAttempt(cut);
				_refilled.TrySetResult(false); // offline: no snapshot soon
				var failure = timedOut ? $"no answer within {_config.ConnectTimeout.TotalSeconds:F0} s" : ex.Message;
				EmergencyLog.Default.Log(_cutBy is null ? LogLevel.Warning : LogLevel.Information, ex, $"EventReplicationService: connect attempt {attempt} failed{CutNote}: {failure}");
				await PauseAsync(CalculateBackoff(attempt));
				_cts.Token.ThrowIfCancellationRequested(); // the host's stop ends the service here, as it always did
			}
		}
		return connected.Value;
	}

	/// <summary>Starts a connect attempt that <see cref="ReconnectNow"/> can cut short, and its connection's watchdog clock.</summary>
	CancellationTokenSource OpenAttempt()
	{
		var attempt = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
		_cutBy = null;
		_cutCounted = false;
		var now = Stopwatch.GetTimestamp();
		Volatile.Write(ref _waitingSince, now);
		Volatile.Write(ref _attemptSince, now);
		lock (_reconnectGate)
		{
			_attempt = attempt;
		}
		return attempt;
	}

	/// <summary>Ends an attempt or its connection: out of ReconnectNow's reach first, then disposed.</summary>
	void CloseAttempt(CancellationTokenSource attempt)
	{
		lock (_reconnectGate)
		{
			if (_attempt == attempt)
			{
				_attempt = null;
			}
		}
		attempt.Dispose();
	}

	/// <summary>" (cut by the …)" when a ReconnectNow or the watchdog cut this connection: its failures are then expected.</summary>
	string CutNote => _cutBy is { } by ? $" (cut by the {by})" : "";

	/// <summary>How long the reader has waited for the frame it waits for; zero while it handles one.</summary>
	TimeSpan Silence
	{
		get
		{
			var since = Volatile.Read(ref _waitingSince);
			return since == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(since);
		}
	}

	/// <summary>
	/// The silence ReconnectNow judges: from the attempt's start until the HELLO reply, then <see cref="Silence"/>. The reader's own
	/// clock starts when it begins waiting, which a loaded runner reached 1.6 s after the master took the socket (CI 16173).
	/// </summary>
	TimeSpan ReconnectSilence
	{
		get
		{
			var since = Volatile.Read(ref _attemptSince);
			return since == 0 ? Silence : Stopwatch.GetElapsedTime(since);
		}
	}

	/// <summary>Cuts a connect attempt or a connection short, naming who did, so its end reads as expected.</summary>
	void CutConnection(CancellationTokenSource attempt, string by)
	{
		_cutBy ??= by;
		CancelInBackground(attempt);
	}

	/// <summary>Cancels without running the callbacks (a socket's abort, a pause's end) on this thread, which may hold the gate; a callback's failure is logged.</summary>
	void CancelInBackground(CancellationTokenSource source)
	{
		source.CancelAsync().ContinueWith(
			  t => EmergencyLog.Default.LogError(t.Exception, "EventReplicationService: a cancellation callback failed.")
			, CancellationToken.None
			, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously
			, TaskScheduler.Default
			);
	}

	/// <inheritdoc />
	/// <remarks>
	/// Acts only while the connection looks dead: during a pause, or not caught up with nothing heard for
	/// <see cref="EventReplicationConfig.ReconnectSilence"/> (two seconds), counted from
	/// the attempt's start until the HELLO reply and from the last frame after it. A master still seeding or cutting a snapshot
	/// before its HELLO, and a catch-up still receiving, are left alone. A caught-up connection is asked whether its master is still
	/// there, and cut when no frame answers within <see cref="EventReplicationConfig.HeartbeatTimeout"/>: after a sleep or a network
	/// change it may be dead without a close. A host calls this on every tab return and network change.
	/// </remarks>
	public void ReconnectNow()
	{
		// Cancelled under the gate: CloseAttempt takes the gate before it disposes, so nothing cancelled here is disposed yet.
		lock (_reconnectGate)
		{
			var dead = _pause is not null || !IsCaughtUp && ReconnectSilence >= _config.ReconnectSilence;
			if (dead)
			{
				EmergencyLog.Default.Stage($"replication: reconnect requested (online: {IsOnline}, frames {ConnectionFrames}, silent {ReconnectSilence.TotalSeconds:F1} s)");
				_reconnectAtOnce = true;
				if (_pause is { } pause)
				{
					CancelInBackground(pause);
				}
				if (_attempt is { } attempt)
				{
					CutConnection(attempt, nameof(ReconnectNow));
				}
			}
			else if (IsCaughtUp && _attempt is not null && _config.HeartbeatTimeout > TimeSpan.Zero)
			{
				EmergencyLog.Default.Stage($"replication: reconnect requested while caught up; probing the connection (silent {Silence.TotalSeconds:F1} s)");
				RequestProbe();
				_watchdogNudge.TrySetResult(); // the probe is timed from now
			}
		}
	}

	/// <summary>Asks the master whether it is still there: the send loop writes a <see cref="CatchUpRequest"/>, and any frame answers it.</summary>
	void RequestProbe()
	{
		if (Interlocked.CompareExchange(ref _probeSince, Stopwatch.GetTimestamp(), 0) == 0)
		{
			_probeToSend = true;
			Wake();
		}
	}

	/// <summary>Waits before the next connect attempt, announcing when it is due; a <see cref="ReconnectNow"/> or the host's stop ends the wait.</summary>
	async Task PauseAsync(TimeSpan delay)
	{
		using var pause = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
		bool atOnce;
		lock (_reconnectGate)
		{
			atOnce = _reconnectAtOnce;
			_reconnectAtOnce = false;
			if (!atOnce)
			{
				_pause = pause;
			}
		}
		if (atOnce)
		{
			EmergencyLog.Default.Stage("replication: reconnecting at once");
		}
		else
		{
			AnnounceNextAttempt(DateTimeOffset.UtcNow + delay);
			await Task.WhenAny(Task.Delay(delay, pause.Token)); // a cut-short pause ends without an exception
			lock (_reconnectGate)
			{
				_pause = null;
				_reconnectAtOnce = false; // the request that cut this pause short is answered by the attempt that follows
			}
			AnnounceNextAttempt(null);
		}
	}

	void AnnounceNextAttempt(DateTimeOffset? at)
	{
		lock (_reconnectGate)
		{
			_nextAttemptAt = at;
		}
		StatusChanged?.Invoke();
	}

	/// <summary>Receives the next frame, telling the catch-up watchdog how long this connection has been waiting for it.</summary>
	async Task<byte[]?> ReceiveWatchedAsync(WebSocket ws)
	{
		Volatile.Write(ref _waitingSince, Stopwatch.GetTimestamp());
		var bytes = await ReceiveFullMessageAsync(ws, _cts.Token);
		Volatile.Write(ref _waitingSince, 0); // handling a frame is not silence: a slow local store never cuts the connection
		Volatile.Write(ref _probeSince, 0); // the master is there: a probe waiting is answered
		return bytes;
	}

	/// <summary>
	/// Takes a dead connection for dead; the next one resumes from the watermark. Until the master answers this connection's
	/// catch-up probe, a silence of <see cref="EventReplicationConfig.CatchUpTimeout"/> cuts it: a master stuck in its backlog read
	/// kept a client "syncing" forever (prod: 606 frames, then nothing, and no CaughtUp). Once caught up, a silence of
	/// <see cref="EventReplicationConfig.HeartbeatInterval"/> asks the master whether it is there, and no answer within
	/// <see cref="EventReplicationConfig.HeartbeatTimeout"/> cuts it: a master gone without a close left the page online, caught up
	/// and stale until a reload (prod 2026-11-14, a deploy).
	/// </summary>
	async Task WatchConnectionAsync(CancellationTokenSource cut)
	{
		var watching = true;
		while (watching && !cut.IsCancellationRequested)
		{
			var nudge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			_watchdogNudge = nudge; // before the look below: a probe asked for after it wakes this wait
			var wait = _isCaughtUp ? WatchLiveness(cut) : WatchCatchUp(cut);
			watching = wait > TimeSpan.Zero;
			if (watching)
			{
				using var nap = CancellationTokenSource.CreateLinkedTokenSource(cut.Token);
				await Task.WhenAny(Task.Delay(wait < TimeSpan.FromHours(1) ? wait : TimeSpan.FromHours(1), nap.Token), nudge.Task); // the connection's end ends the wait
				nap.Cancel(); // a nudge ended it early: its timer goes now, not when it would have fired
			}
		}
	}

	/// <summary>Cuts a catch-up silent for <see cref="EventReplicationConfig.CatchUpTimeout"/>; returns how long to wait before looking again, zero when done.</summary>
	TimeSpan WatchCatchUp(CancellationTokenSource cut)
	{
		var timeout = _config.CatchUpTimeout;
		var silence = Silence;
		TimeSpan wait;
		if (timeout <= TimeSpan.Zero)
		{
			wait = _config.HeartbeatInterval > TimeSpan.Zero ? _config.HeartbeatInterval : TimeSpan.Zero; // unwatched: look again for the caught-up state, if that is watched
		}
		else if (silence >= timeout)
		{
			EmergencyLog.Default.LogError($"EventReplicationService: no frame for {silence.TotalSeconds:F0} s and no CaughtUp after {ConnectionFrames} frames (online: {IsOnline}); the connection is taken for dead and opened again from watermark {ServerWatermark}.");
			_cutCounted = _awaitingSnapshot && _snapshotHeader is null; // counted here: the end of the pass does not count it again
			if (_cutCounted && ++_snapshotsCutShort >= 2)
			{
				_snapshotRefused = true; // a snapshot the master cannot cut in time would cut every connection: this run replays
			}
			CutConnection(cut, "catch-up watchdog");
			wait = TimeSpan.Zero;
		}
		else
		{
			wait = timeout - silence;
		}
		return wait;
	}

	/// <summary>Probes a caught-up connection gone silent and cuts one whose probe goes unanswered; returns how long to wait before looking again, zero when done.</summary>
	TimeSpan WatchLiveness(CancellationTokenSource cut)
	{
		var interval = _config.HeartbeatInterval;
		// Writes awaiting their ack hold the master's answers behind them (a peer's snapshot or seeding holds its global gate): a probe waits longer then.
		var timeout = _lastSentEventId != _eventReplicationState.LastEventIdFromMe && _config.HeartbeatTimeoutWhileWriting > _config.HeartbeatTimeout
			? _config.HeartbeatTimeoutWhileWriting
			: _config.HeartbeatTimeout;
		var probeSince = Volatile.Read(ref _probeSince);
		var silence = Silence;
		TimeSpan wait;
		if (timeout <= TimeSpan.Zero)
		{
			wait = TimeSpan.Zero; // no heartbeat: a caught-up connection is not watched
		}
		else if (probeSince != 0)
		{
			var unanswered = Stopwatch.GetElapsedTime(probeSince);
			if (unanswered >= timeout)
			{
				EmergencyLog.Default.LogWarning($"EventReplicationService: no answer from the master for {unanswered.TotalSeconds:F0} s ({silence.TotalSeconds:F0} s silent) on a caught-up connection; it is taken for dead and opened again from watermark {ServerWatermark}.");
				CutConnection(cut, "heartbeat");
				wait = TimeSpan.Zero;
			}
			else
			{
				wait = timeout - unanswered;
			}
		}
		else if (interval > TimeSpan.Zero && silence >= interval)
		{
			RequestProbe();
			wait = timeout;
		}
		else if (interval > TimeSpan.Zero)
		{
			wait = interval - silence;
		}
		else
		{
			wait = TimeSpan.FromHours(1); // probes only on ReconnectNow, which wakes this wait
		}
		return wait;
	}

	/// <summary>
	/// Waits for a connection's reader. Whatever ends it ends the connection, which the service then opens again: its exception
	/// was left in an unobserved task, so replication stalled with no trace and IsOnline stayed true (dev 2026-10-23).
	/// </summary>
	async Task ObserveAsync(Task reader, WebSocket connection)
	{
		try
		{
			await reader;
		}
		catch (OperationCanceledException ex) when (_cts.IsCancellationRequested)
		{
			EmergencyLog.Default.LogDebug(ex, "EventReplicationService: the reader stopped with the service.");
		}
		catch (Exception ex) when (_cutBy is { } by && ex is WebSocketException or OperationCanceledException)
		{
			EmergencyLog.Default.LogInformation(ex, $"EventReplicationService: the reader stopped as the connection was cut by the {by}; reconnecting.");
		}
		catch (Exception ex)
		{
			// Tolerable: the next connection resumes from the persisted cursor. A frame that fails every time shows as repeated errors.
			EmergencyLog.Default.LogError(ex, "EventReplicationService: the reader stopped on an exception; reconnecting.");
			HaltWhenRefused(connection); // a browser's socket throws on the master's close, where others end the read
		}
		finally
		{
			IsOnline = false;
			EmergencyLog.Default.Stage($"replication: reader ended after {FramesReceived} frames");
		}
	}

	/// <summary>
	/// The pause before connecting again: half a second, doubling with each failure in a row, at most eight seconds, each within 20 %
	/// below or above (at the cap only below it), so the clients a server restart dropped together do not retry in lockstep.
	/// </summary>
	internal TimeSpan CalculateBackoff(int failures)
	{
		var middle = Math.Min(8_000, 500 * (1 << Math.Min(failures, 6)));
		var spread = middle < 8_000 ? 0.4 : 0.2; // at the cap the spread stays, below it
		return TimeSpan.FromMilliseconds(Math.Min(8_000, middle * (0.8 + spread * Random.Shared.NextDouble())));
	}

	/// <inheritdoc />
	/// <remarks>
	/// <see cref="TryClearLocalStorageAsync"/>, waiting 1.5 s for the other pages: an outcome other than cleared throws. Over a log no
	/// other page shares the saved cursors go before the log: over a log that was wiped, or filled again since, they skip what it no
	/// longer holds, while a full log without cursors costs a resend. No cursor is saved between the two steps, nor after them: the
	/// run ends (WI 487). Until the log is wiped the run goes on as before, so a refused try leaves a page that syncs.
	/// </remarks>
	public async Task ClearLocalStorageAsync()
	{
		var outcome = await TryClearLocalStorageAsync(ReleaseWait);
		if (outcome == ClearOutcome.Busy)
		{
			throw new InvalidOperationException("The local log was not wiped: another page holds it and is in use. Try again once it is idle there, or close it.");
		}
		else if (outcome == ClearOutcome.NotSafe)
		{
			throw new InvalidOperationException("The local log was not wiped: it holds edits the server has not answered, made in this page or in another one.");
		}
	}

	/// <summary>
	/// Force Resync: the local log is wiped once every other page over it let go within <paramref name="wait"/> (each then reloads), and
	/// the log holds no edit the master has not answered, nor one waits to be stored. Cleared, this run has ended and an edit made before
	/// the reload is refused; the page reloads and takes the
	/// master's snapshot. Busy or not safe, the run goes on as before. A run that ended already answers how it ended. This page's own
	/// log is checked before any other page is asked, so none lets go for nothing.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The log could not be checked past the acknowledged position (a record that cannot be read, a storage or state store that fails):
	/// nothing is cleared, and the failure itself is the inner exception. A record that cannot be read is never cleared nor stepped over.
	/// </exception>
	/// <remarks>
	/// Only what lies past the acknowledged position is read. The master holds the rest, and a clear takes it unread: a damaged record
	/// there goes with the log unnoticed.
	/// </remarks>
	public async Task<ClearOutcome> TryClearLocalStorageAsync(TimeSpan wait, CancellationToken cancellationToken = default)
	{
		ClearOutcome outcome;
		_resyncAsked = true;
		await WaitForAnswersAsync(wait, cancellationToken);
		await _saves.WaitAsync(cancellationToken);
		try
		{
			if (_ended)
			{
				outcome = _wiped ? ClearOutcome.Cleared : ClearOutcome.Busy; // wiped here already, or let go for another page's clear
			}
			else
			{
				try
				{
					outcome = _storage is not ISharedAppendStorage shared ? await WipeAloneAsync(cancellationToken)
						: await HoldsUnansweredEditsAsync(cancellationToken) ? ClearOutcome.NotSafe // looked at before the other pages are asked: one that would decline over the same log is not asked for nothing
						: await shared.ClearAloneAsync(new ClearRequest(wait, IsSafeToWipeAsync, EndAfterWipeAsync) { EndsHolder = true, }, cancellationToken);
				}
				catch (Exception ex) when (_wiped)
				{
					// Tolerable: the log is empty and the run ended, so the page must reload, whatever failed after. The state saved before the
					// wipe holds no cursor, and the next run clears any it finds over an empty log.
					EmergencyLog.Default.LogError(ex, $"EventReplicationService: the local log of stream {StreamKey} was wiped, and a step after it failed.");
					outcome = ClearOutcome.Cleared;
				}
			}
		}
		finally
		{
			_saves.Release();
		}
		return outcome;
	}

	// This run wiped the log (Force Resync), as opposed to letting go for another page's clear.
	volatile bool _wiped;

	/// <summary>
	/// Under <see cref="_saves"/>, holding the log alone: the saved cursors go first, then the log, unless an edit made here since the
	/// first try awaits an answer, or the log holds one the master may not have, any page's.
	/// </summary>
	async Task<bool> IsSafeToWipeAsync(CancellationToken cancellationToken)
	{
		var safe = !await HoldsUnansweredEditsAsync(cancellationToken);
		if (safe)
		{
			await SaveFreshStateAsync(_eventReplicationState.MyNodeId, cancellationToken);
			safe = CountEditsAwaitingAnswer() == 0; // made during the save
		}
		return safe;
	}

	/// <summary>Whether an edit made here since the first try awaits its answer, or the log holds one the master may not have, any page's.</summary>
	async Task<bool> HoldsUnansweredEditsAsync(CancellationToken cancellationToken)
		=> CountEditsAwaitingAnswer() > 0 || await HoldsUnansweredEventsAsync(cancellationToken);

	/// <summary>The streams the log holds: a clear takes them all. A log that cannot tell holds this connection's.</summary>
	async Task<List<Guid>> ReadStreamIdsAsync(CancellationToken cancellationToken)
		=> _storage is IEventStreamIndex index ? await index.EnumerateStreamIdsAsync(cancellationToken).ToListAsync(cancellationToken) : [StreamKey];

	/// <summary>
	/// An edit just made is on its way to the master: its answer is waited for, at most that long, before a resync is refused over it.
	/// Offline no answer comes.
	/// </summary>
	async Task WaitForAnswersAsync(TimeSpan wait, CancellationToken cancellationToken)
	{
		var limit = Task.Delay(wait, cancellationToken);
		var waiting = true;
		while (waiting)
		{
			Task answered;
			lock (_skipSet)
			{
				answered = _nextAnswer.Task; // taken before the look: an answer that comes during it ends the wait below
			}
			waiting = IsOnline && !_ended && !limit.IsCompleted && await HoldsUnansweredEventsAsync(cancellationToken);
			if (waiting)
			{
				await Task.WhenAny(answered, limit);
			}
		}
	}

	// Under _skipSet. Completes with the master's next answer to an own event.
	TaskCompletionSource _nextAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

	/// <summary>Whether the log holds, in any stream, an event past the acknowledged one that the master neither sent nor answered in this run.</summary>
	async Task<bool> HoldsUnansweredEventsAsync(CancellationToken cancellationToken)
	{
		var unanswered = false;
		try
		{
			var streams = await ReadStreamIdsAsync(cancellationToken);
			for (var i = 0; !unanswered && i < streams.Count; i++)
			{
				// This connection's cursor is its own stream's, or the only one's when the master names the stream. Another stream's is the saved one.
				var own = streams[i] == StreamKey || streams[i] == default || StreamKey == default && streams.Count == 1;
				var after = own ? _eventReplicationState.LastSequenceFromMe
					: _stateStore is null ? default
					: (await _stateStore.LoadAsync(streams[i], cancellationToken))?.LastSequenceFromMe ?? default;
				unanswered = await HoldsUnansweredEventsAsync(streams[i], after, cancellationToken);
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException) // whatever the storage or the state store throws: a record that cannot be read, or any other failure
		{
			throw new LocalLogCheckException($"EventReplicationService: the local log of stream {StreamKey} could not be checked past the last event the master acknowledged ({ex.GetType().Name}). Nothing was cleared: the log is kept as it is.", ex);
		}
		return unanswered;
	}

	async Task<bool> HoldsUnansweredEventsAsync(Guid streamId, Guid after, CancellationToken cancellationToken)
	{
		var unanswered = false;
		await using var events = _storage.ReadStreamAsync(streamId, after, cancellationToken).GetAsyncEnumerator(cancellationToken);
		while (!unanswered && await events.MoveNextAsync())
		{
			var ev = events.Current;
			lock (_skipSet)
			{
				unanswered = ev is not StreamSnapshotEvent && !_heldByMaster.Contains(ev.EventId) && !_answered.Contains(ev.EventId);
			}
		}
		return unanswered;
	}

	/// <summary>Right after the wipe, still holding the log alone: the run ends before anything it receives lands in the emptied log.</summary>
	async Task<bool> EndAfterWipeAsync(CancellationToken cancellationToken)
	{
		_wiped = true;
		_ended = true;
		_cts.Cancel();
		Wake();
		await SaveFreshStateAsync(_eventReplicationState.MyNodeId, cancellationToken);
		return false; // no snapshot is stored now: the page reloads and takes it
	}

	/// <summary>Only the node id is kept. Saved before a clear and again after it: a clear that takes the log's metadata takes the first.</summary>
	async Task SaveFreshStateAsync(Guid nodeId, CancellationToken cancellationToken)
	{
		if (_stateStore is not null)
		{
			await _stateStore.SaveAsync(StreamKey, new EventReplicationState { MyNodeId = nodeId }, cancellationToken);
		}
	}

	/// <summary>A log no other page shares: wiped as before, the saved cursors first.</summary>
	async Task<ClearOutcome> WipeAloneAsync(CancellationToken cancellationToken)
	{
		var outcome = ClearOutcome.NotSafe;
		if (await IsSafeToWipeAsync(cancellationToken))
		{
			await WipeLogAsync();
			outcome = ClearOutcome.Cleared;
			await EndAfterWipeAsync(cancellationToken);
		}
		return outcome;
	}

	/// <summary>
	/// Before the run starts, and before anything reads the log: a local log holding more than <see cref="EventReplicationConfig.StartFreshAfter"/>
	/// events is cleared when it holds this stream alone, the master has acknowledged everything in it and can be reached, this client
	/// takes snapshots, and every other page over it let go: this load then takes the master's snapshot instead of replaying the log. It
	/// holds the log alone until this run stores the snapshot (at most 10 s), and this page's own edits wait as long, so nothing comes
	/// before it. Anything else keeps the log, and the load replays it as before. True when cleared. A log that cannot be checked
	/// throws: at page load, where the app calls this.
	/// </summary>
	/// <exception cref="InvalidOperationException">
	/// The log could not be checked past the acknowledged position (a record that cannot be read, a storage or state store that fails):
	/// nothing is cleared, and the failure itself is the inner exception. A record that cannot be read is never cleared nor stepped over.
	/// </exception>
	/// <remarks>
	/// Only what lies past the acknowledged position is read. The master holds the rest, and a clear takes it unread: a damaged record
	/// there goes with the log unnoticed.
	/// </remarks>
	public async Task<bool> StartFreshIfLongAsync(CancellationToken cancellationToken = default)
	{
		var cleared = false;
		if (_config.StartFreshAfter > 0 && StreamKey != default && _storage is IEventIdIndex index and ISharedAppendStorage shared)
		{
			var held = await index.EnumerateEventIdsAsync(cancellationToken).Take(_config.StartFreshAfter + 1).CountAsync(cancellationToken); // past the limit, the rest need not be counted
			if (held > _config.StartFreshAfter)
			{
				var saved = _stateStore is null ? null : await _stateStore.LoadAsync(StreamKey, cancellationToken);
				var kept = !TakesSnapshots ? "kept, this client takes no snapshots"
					: await FindWhyKeptAsync(saved, cancellationToken) // asked before the other pages are: none lets go for nothing
					?? (await CanReachMasterAsync(cancellationToken) ? null : "kept, the master cannot be reached");
				if (kept is null)
				{
					var nodeId = saved!.MyNodeId; // the run has not loaded it yet
					var emptied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
					var clearing = shared.ClearAloneAsync(new ClearRequest(ReleaseWait, ct => IsSafeToStartFreshAsync(nodeId, ct), ct => RefillFreshAsync(nodeId, emptied, ct)), cancellationToken);
					await Task.WhenAny(clearing, emptied.Task);
					cleared = emptied.Task.IsCompleted;
					if (cleared)
					{
						_ = ObserveRefillAsync(clearing); // the hold alone ends with the snapshot
					}
					else
					{
						var outcome = await clearing;
						cleared = outcome == ClearOutcome.Cleared; // emptied, though its refill never began
						kept = cleared ? null : outcome == ClearOutcome.NotSafe ? "kept, an event came after the last one the master acknowledged" : "kept, another page is using it";
					}
				}
				EmergencyLog.Default.Stage($"replication: the local log holds over {_config.StartFreshAfter} events: {kept ?? "cleared, this load takes the master's snapshot"}");
			}
		}
		return cleared;
	}

	/// <summary>Holding the log alone: the check again, as the other pages may have moved it; safe, only the node id is kept.</summary>
	async Task<bool> IsSafeToStartFreshAsync(Guid nodeId, CancellationToken cancellationToken)
	{
		var saved = _stateStore is null ? null : await _stateStore.LoadAsync(StreamKey, cancellationToken);
		var safe = await FindWhyKeptAsync(saved, cancellationToken) is null;
		if (safe)
		{
			await SaveFreshStateAsync(nodeId, cancellationToken);
		}
		return safe;
	}

	/// <summary>After the clear, still holding the log alone: true once this run stored the snapshot, false when it cannot or after 10 s.</summary>
	async Task<bool> RefillFreshAsync(Guid nodeId, TaskCompletionSource emptied, CancellationToken cancellationToken)
	{
		await SaveFreshStateAsync(nodeId, CancellationToken.None); // the clear took the first one where the state lives beside the log; not given up, the log is empty whatever the time
		emptied.TrySetResult();
		bool refilled;
		try
		{
			refilled = await _refilled.Task.WaitAsync(RefillWait, cancellationToken);
		}
		catch (TimeoutException ex)
		{
			// Tolerable: nothing is lost, the master holds it all. The other pages let go and write nothing before they reload; an edit made in
			// this one now comes before the snapshot, and shows as it was until the next resync (TODO.md, "Client log compaction").
			EmergencyLog.Default.LogWarning(ex, $"EventReplicationService: no snapshot of stream {StreamKey} within {RefillWait.TotalSeconds:F0} s of the fresh start; the other pages have the log again.");
			refilled = false;
		}
		return refilled;
	}

	async Task ObserveRefillAsync(Task<ClearOutcome> clearing)
	{
		try
		{
			await clearing;
		}
		catch (Exception ex) // logged here: nothing else awaits the hold alone once the log was cleared
		{
			EmergencyLog.Default.LogError(ex, $"EventReplicationService: the fresh start of stream {StreamKey} failed after the clear; the other pages have the log again.");
		}
	}

	/// <summary>Whether a cold run of this client asks the master for a snapshot.</summary>
	bool TakesSnapshots => _config.RequestSnapshot
		&& _foldsSnapshots
		&& StreamKey != default
		&& _config.HelloKind is ReplicationHelloKind.UserDefaultMainStream or ReplicationHelloKind.SubscribeTo;

	/// <summary>Opens a connection to the master and closes it unused: offline, the local log is all this client has.</summary>
	async Task<bool> TryReachMasterAsync(CancellationToken cancellationToken)
	{
		var reached = false;
		using var socket = new ClientWebSocket();
		_config.ConfigureSocket?.Invoke(socket.Options);
		using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		limit.CancelAfter(ReachWait);
		try
		{
			await socket.ConnectAsync(_config.ResolveEndpointUri().AddVersionQuery(), limit.Token);
			reached = true;
			await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token);
		}
		catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
		{
			// Tolerable: not reached, the log is kept; reached but not closed politely, the socket is dropped.
			EmergencyLog.Default.LogInformation(ex, $"EventReplicationService: the master was {(reached ? "reached" : "not reached")} before a fresh start of stream {StreamKey}: {ex.Message}");
		}
		return reached;
	}

	/// <summary>Why a long log must stay: what clearing it could lose. Null when nothing.</summary>
	async Task<string?> FindWhyKeptAsync(EventReplicationState? saved, CancellationToken cancellationToken)
	{
		string? kept = null;
		if (saved is null || saved.LastSequenceFromMe == default)
		{
			kept = "kept, no record of where the master's acknowledgements reach in it";
		}
		else
		{
			try
			{
				if ((await ReadStreamIdsAsync(cancellationToken)).Any(stream => stream != StreamKey && stream != default))
				{
					kept = "kept, it holds another stream's events too";
				}
				else if (await _storage.ReadStreamAsync(StreamKey, saved.LastSequenceFromMe, cancellationToken).AnyAsync(cancellationToken))
				{
					kept = "kept, it holds events after the last one the master acknowledged";
				}
			}
			catch (Exception ex) when (ex is not OperationCanceledException) // whatever the storage or the state store throws: a record that cannot be read, or any other failure
			{
				throw new LocalLogCheckException($"EventReplicationService: the local log of stream {StreamKey} could not be checked past the last event the master acknowledged ({ex.GetType().Name}). Nothing was cleared: the log is kept as it is.", ex);
			}
		}
		return kept;
	}

	/// <summary>
	/// Another page asks to clear the log. Declined while an edit of this page awaits the master, or sits in the log unsent; otherwise
	/// this run ends, as for a Force Resync, so nothing it saves or stores lands in a log another page cleared, and the page hears
	/// once it has the log again.
	/// </summary>
	async Task YieldAsync(YieldRequest request)
	{
		if (!_ended)
		{
			if (!request.WasReset.IsCompleted && await KeepsLogAsync()) // answered already: cleared while this page was frozen, too late to decline
			{
				request.Decline();
			}
			else
			{
				await _saves.WaitAsync();
				try
				{
					_ended = true;
					_cts.Cancel();
					Wake();
				}
				finally
				{
					_saves.Release();
				}
				_ = TellReleasedAsync(request.WasReset);
			}
		}
	}

	/// <summary>Whether this page declines another page's clear: over an unsent edit, or over a log it cannot check.</summary>
	async Task<bool> KeepsLogAsync()
	{
		bool keeps;
		try
		{
			keeps = await HoldsUnsentEditsAsync();
		}
		catch (LocalLogCheckException ex)
		{
			// Not rethrown: the asker is another page, and this page's answer is to keep the log. Its own reads and clears throw over the same record.
			EmergencyLog.Default.LogError(ex, $"EventReplicationService: another page asked to clear the local log of stream {StreamKey}; declined, its log could not be checked.");
			keeps = true;
		}
		return keeps;
	}

	async Task<bool> HoldsUnsentEditsAsync()
	{
		bool awaiting;
		lock (_skipSet)
		{
			awaiting = _awaitingVerdict.Count > 0;
		}
		return awaiting || await HoldsUnansweredEventsAsync(CancellationToken.None);
	}

	async Task TellReleasedAsync(Task<bool> wasReset)
	{
		var reset = false;
		try
		{
			reset = await wasReset;
		}
		catch (Exception ex) // told all the same: the run has ended
		{
			EmergencyLog.Default.LogError(ex, $"EventReplicationService: whether the local log of stream {StreamKey} was cleared while this page let go is not known.");
		}
		Action<bool>? listeners;
		lock (_releaseGate)
		{
			_released = reset;
			listeners = _localLogReleased;
		}
		try
		{
			listeners?.Invoke(reset);
		}
		catch (Exception ex) // a listener's: nothing else awaits it
		{
			EmergencyLog.Default.LogError(ex, $"EventReplicationService: a listener failed on hearing that this page let go of the local log of stream {StreamKey}.");
		}
	}

	/// <summary>Own edits since the first try of a Force Resync the master has not answered: they are only here, so no try wipes while one is.</summary>
	int CountEditsAwaitingAnswer()
	{
		lock (_skipSet)
		{
			return _editsSinceResync.Count(id => !_answered.Contains(id) && !_heldByMaster.Contains(id)); // sent back, it holds it
		}
	}

	/// <summary>Empties the local log; the caller has cleared the saved cursors first.</summary>
	async Task WipeLogAsync()
	{
		if (_storage is IClearableAppendStorage clearable)
		{
			await clearable.ClearAllAsync();
		}
	}
}
