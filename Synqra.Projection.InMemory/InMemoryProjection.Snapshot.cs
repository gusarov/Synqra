using Microsoft.Extensions.Logging;
using Synqra.BinarySerializer;
using Synqra.Projection;

namespace Synqra;

// Stream snapshots (plans/snapshot.md): a client folds the snapshot its log starts with; a master built on this projection cuts one.
public partial class InMemoryProjection
{
	/// <summary>
	/// Folds a stream snapshot the client keeps in its log: every record is added as its entity, facet or link, as a replay
	/// (no activator runs), roots first, so a facet or a link always finds its owner. An entity's version is the one it had on
	/// the master. A record this projection cannot take (a type it does not know, a vetoed facet, a chunk that does not decode) is
	/// logged and stepped over by itself: the client is never sent the snapshot's state again, so one bad record must not cost it
	/// the records after it.
	/// </summary>
	/// <remarks>
	/// The first snapshot this projection folds is added on top of what it holds, as it always was: a cold load's, which writes made
	/// while it arrived may precede in the log. One folded after it is a compaction's (plans/snapshot.md §6), the master's state as of
	/// now: a compaction needs a snapshot in the log. Every entity that differs from it (an entity, facet or link missing or with other
	/// data, or one only here) is rebuilt from it, and the difference is logged once at Warning with the ids: a browser log that lost
	/// events (TODO.md, "Missing events in a browser log") heals and says so. Such a snapshot is decoded whole first: one this build
	/// cannot read in full changes nothing (a record it misses would count as "only here" and be removed), and its cut is withdrawn, so
	/// the records before it stay. An entity this projection's own events after it in the log touched (applied when submitted, the
	/// snapshot cut before them) keeps its state.
	/// </remarks>
	public async Task VisitAsync(StreamSnapshotEvent ev, EventVisitorContext ctx)
	{
		var compaction = _snapshotFolded;
		_snapshotFolded = true;
		if (compaction)
		{
			await FoldCompactionAsync(ev);
		}
		else
		{
			await FoldLoadedAsync(ev);
		}
	}

	// Whether this projection has folded a snapshot of its stream: the next one is a compaction's.
	bool _snapshotFolded;

	// A loaded snapshot, every record added on top of what this projection holds.
	async Task FoldLoadedAsync(StreamSnapshotEvent ev)
	{
		var reader = new SnapshotChunkReader(new SnapshotSchema(_serializerFactory).CreateReader(ev.Header));
		var owners = new Dictionary<Guid, (TypeMetadata Type, Guid Version)>();
		var applied = 0L;
		var skipped = 0L;
		foreach (var chunk in ev.Chunks.OrderBy(x => x.Index))
		{
			List<SnapshotRecord> records;
			try
			{
				records = reader.Read(chunk);
			}
			catch (Exception ex)
			{
				EmergencyLog.Default.LogError(ex, $"InMemoryProjection: chunk {chunk.Index} of snapshot {ev.Header.SnapshotId} of stream {StreamId} does not decode; its {chunk.Count} records are stepped over.");
				records = [];
				skipped += chunk.Count;
			}
			foreach (var record in records)
			{
				if (await TryApplyRecordAsync(ev, record, owners))
				{
					applied++;
				}
				else
				{
					skipped++;
				}
			}
		}
		EmergencyLog.Default.Stage($"projection {StreamId}: snapshot at {ev.Header.Watermark} applied, {applied} records, {owners.Count} entities, {skipped} stepped over");
	}

	// A compaction's snapshot: decoded whole, then every entity that differs from it is rebuilt, unless an own later event touched it.
	async Task FoldCompactionAsync(StreamSnapshotEvent ev)
	{
		var records = new List<SnapshotRecord>();
		var incomplete = false;
		SnapshotChunkReader? reader = null;
		try
		{
			reader = new SnapshotChunkReader(new SnapshotSchema(_serializerFactory).CreateReader(ev.Header));
		}
		catch (SnapshotSchemaRefusedException refused)
		{
			EmergencyLog.Default.LogError(refused, $"InMemoryProjection: compaction snapshot {ev.Header.SnapshotId} of stream {StreamId} has a header this build refuses.");
			incomplete = true;
		}
		foreach (var chunk in reader is null ? Enumerable.Empty<SnapshotChunk>() : ev.Chunks.OrderBy(x => x.Index))
		{
			try
			{
				records.AddRange(reader!.Read(chunk));
			}
			catch (Exception ex)
			{
				EmergencyLog.Default.LogError(ex, $"InMemoryProjection: chunk {chunk.Index} of compaction snapshot {ev.Header.SnapshotId} of stream {StreamId} does not decode.");
				incomplete = true;
			}
		}
		if (incomplete)
		{
			EmergencyLog.Default.LogError($"InMemoryProjection: compaction snapshot {ev.Header.SnapshotId} of stream {StreamId} does not decode in full; it changes nothing here and the records before it stay.");
			if (_eventStorage is IEventLogCompaction compaction)
			{
				compaction.WithdrawCut(StreamId, ev.SequenceId);
			}
		}
		else
		{
			await RebuildFromAsync(ev, records, await FindOwnLaterAsync(ev));
		}
	}

	// The entities this projection's own events after the snapshot touched: in the log after it, applied when submitted, not yet reached.
	async Task<HashSet<Guid>> FindOwnLaterAsync(StreamSnapshotEvent ev)
	{
		var touched = new HashSet<Guid>();
		if (_ownAhead.Count > 0 && _eventStorage is { } log)
		{
			await foreach (var later in log.ReadStreamAsync(StreamId, ev.SequenceId))
			{
				if (later is SingleObjectEvent single && _ownAhead.Contains(later.EventId))
				{
					touched.Add(single.TargetId);
					if (single is ComponentAddedEvent { Data: Link link, })
					{
						touched.Add(link.SourceId);
						touched.Add(link.TargetId);
					}
				}
			}
		}
		return touched;
	}

	async Task RebuildFromAsync(StreamSnapshotEvent ev, List<SnapshotRecord> records, HashSet<Guid> ownLater)
	{
		var rebuilt = await RemoveDifferingAsync(ev, records, ownLater);
		var owners = new Dictionary<Guid, (TypeMetadata Type, Guid Version)>();
		var applied = 0L;
		var skipped = 0L;
		foreach (var record in records)
		{
			if (ownLater.Contains(record.Owner ?? record.ComponentId))
			{
				// its state is the snapshot's and the own events after it, already applied
			}
			else if (Holds(record))
			{
				if (record.IsRoot)
				{
					owners[record.ComponentId] = (TypeMetadataProvider.GetTypeMetadata(record.Data.GetType()), GetLastEventId(record.ComponentId)); // its missing facets hang on it
				}
			}
			else if (await TryApplyRecordAsync(ev, record, owners))
			{
				applied++;
			}
			else
			{
				skipped++;
			}
		}
		EmergencyLog.Default.Stage($"projection {StreamId}: compaction snapshot at {ev.Header.Watermark} applied, {applied} records, {owners.Count} entities, {skipped} stepped over, {rebuilt} entities rebuilt, {ownLater.Count} kept for own later writes");
	}

	// Whether this projection holds the record already: an entity, a link or a facet by its id.
	bool Holds(SnapshotRecord record)
		=> record.IsRoot ? _attachedObjectsById.ContainsKey(record.ComponentId)
			: record.Data is Link ? _linksById.ContainsKey(record.ComponentId)
			: _componentOwners.ContainsKey(record.ComponentId)
			;

	/// <summary>
	/// Removes every entity that differs from the snapshot, so the records that follow add it again as the master holds it: one whose
	/// data, facets or links differ, and one the master does not hold. An entity the snapshot holds and this projection lacks is simply
	/// added by them. Returns how many entities differed, after logging them.
	/// </summary>
	async Task<int> RemoveDifferingAsync(StreamSnapshotEvent ev, List<SnapshotRecord> records, HashSet<Guid> ownLater)
	{
		var copier = new DataCopier(_serializerFactory.CreateSerializer());
		var byEntity = records.ToLookup(record => record.Owner ?? record.ComponentId);
		var differing = new List<Guid>();
		var missing = 0;
		foreach (var entity in byEntity)
		{
			if (ownLater.Contains(entity.Key))
			{
				// kept: own writes after the snapshot changed it
			}
			else if (!_attachedObjectsById.ContainsKey(entity.Key))
			{
				missing++;
			}
			else if (Differs(entity.Key, entity.ToList(), copier))
			{
				differing.Add(entity.Key);
			}
		}
		var extra = _attachedObjectsById
			.Where(x => x.Value.Target is not null and not Command && !byEntity.Contains(x.Key) && !ownLater.Contains(x.Key))
			.Select(x => x.Key)
			.ToList()
			;
		if (missing > 0 || differing.Count > 0 || extra.Count > 0)
		{
			EmergencyLog.Default.LogWarning($"InMemoryProjection: stream {StreamId} differed from the master's snapshot {ev.Header.SnapshotId} at {ev.Header.Watermark}: {missing} entities missing here, {differing.Count} that differ ({FormatIds(differing)}), {extra.Count} only here ({FormatIds(extra)}); they are rebuilt from the snapshot.");
		}
		foreach (var id in differing.Concat(extra))
		{
			if (TryGetModel(id, out var data) && data.Model is not null)
			{
				await VisitAsync(new ComponentDeletedEvent
				{
					EventId = ev.EventId,
					CommandId = ev.CommandId,
					StreamId = StreamId,
					TargetId = id,
					TargetTypeId = TypeMetadataProvider.GetTypeMetadata(data.Model.GetType()).TypeId,
					CollectionId = TypeMetadataProvider.GetTypeMetadata(data.Model.GetType()).CollectionId,
					ComponentTypeId = TypeMetadataProvider.GetTypeMetadata(data.Model.GetType()).TypeId,
					ComponentId = id,
				}, new EventVisitorContext { IsReplay = true, });
			}
		}
		return missing + differing.Count + extra.Count;
	}

	string FormatIds(List<Guid> ids) => string.Join(", ", ids.Take(20)) + (ids.Count > 20 ? ", …" : "");

	// An entity this projection holds differs from its snapshot records when any of them is missing here or holds other data, or when
	// it owns a facet or a link the snapshot does not name.
	bool Differs(Guid id, List<SnapshotRecord> records, DataCopier copier)
	{
		var differs = false;
		var named = records.Select(record => record.ComponentId).ToHashSet();
		foreach (var record in records)
		{
			var local = record.IsRoot ? ResolveObject(id)
				: record.Data is Link ? (_linksById.TryGetValue(record.ComponentId, out var link) ? link : null)
				: FindFacet(id, record.ComponentId);
			differs = differs || local is null || !copier.Write(local).AsSpan().SequenceEqual(copier.Write(record.Data));
		}
		if (!differs && ResolveObject(id) is IComponentContainer container)
		{
			differs = container.Components.OfType<IIdentifiable<Guid>>().Any(facet => facet is not Link && !named.Contains(facet.Id))
				|| _linksById.Values.Any(link => link.SourceId == id && !named.Contains(link.LinkId));
		}
		return differs;
	}

	object? FindFacet(Guid owner, Guid facetId)
		=> ResolveObject(owner) is IComponentContainer container
			? container.Components.OfType<IIdentifiable<Guid>>().FirstOrDefault(facet => facet.Id == facetId)
			: null
			;

	/// <summary>One record of a snapshot, applied in place: not through AcceptAsync, since the records are not events of the log and only the snapshot moves the cursor.</summary>
	async Task<bool> TryApplyRecordAsync(StreamSnapshotEvent ev, SnapshotRecord record, Dictionary<Guid, (TypeMetadata Type, Guid Version)> owners)
	{
		var applied = false;
		try
		{
			var type = TypeMetadataProvider.GetTypeMetadata(record.Data.GetType());
			(TypeMetadata Type, Guid Version) owner = record.IsRoot
				? (type, record.Version ?? ev.EventId)
				: owners.TryGetValue(record.Owner!.Value, out var known) ? known : throw new InvalidOperationException("its owner is not in the snapshot");
			await VisitAsync(new ComponentAddedEvent
			{
				EventId = owner.Version,
				CommandId = ev.CommandId,
				StreamId = StreamId,
				TargetId = record.Owner ?? record.ComponentId,
				TargetTypeId = owner.Type.TypeId,
				CollectionId = owner.Type.CollectionId,
				ComponentTypeId = type.TypeId,
				ComponentId = record.ComponentId,
				Data = record.Data,
			}, new EventVisitorContext { IsReplay = true, });
			if (record.IsRoot)
			{
				owners[record.ComponentId] = owner; // only an entity that landed owns facets and links
			}
			applied = true;
		}
		catch (Exception ex)
		{
			EmergencyLog.Default.LogError(ex, $"InMemoryProjection: snapshot {ev.Header.SnapshotId} of stream {StreamId} holds {record}, which this projection cannot take; stepped over.");
		}
		return applied;
	}

	/// <summary>
	/// The stream's state at this projection's cursor (plans/snapshot.md §4), for a master that serves snapshots from its
	/// in-memory projection: the log is caught up first and the records are copied, all under the write gate, so no write lands
	/// in between and later writes do not reach the copies. Null when the stream holds no entity.
	/// </summary>
	public Task<SnapshotCut?> CutAsync(CancellationToken cancellationToken = default)
		=> _gate.RunAsync(async () =>
		{
			if (_eventStorage is not null)
			{
				var log = _eventStorage;
				await CatchUpAsync(after => log.ReadStreamAsync(StreamId, after, cancellationToken), isReplay: Cursor == default, cancellationToken);
			}
			var records = CopyRecords();
			return records.Count == 0 ? null : new SnapshotCut(Cursor, records.ToAsyncEnumerable());
		});

	// Roots first, then each owner's facets and links: a record never arrives before the entity it hangs on.
	List<SnapshotRecord> CopyRecords()
	{
		var copier = new DataCopier(_serializerFactory.CreateSerializer());
		var roots = new List<SnapshotRecord>();
		var hanging = new List<SnapshotRecord>();
		foreach (var (id, reference) in _attachedObjectsById.OrderBy(x => x.Key))
		{
			var model = reference.Target;
			if (model is not null and not Command && _attachedObjects.TryGetValue(model, out var attached) && attached is not null)
			{
				roots.Add(new SnapshotRecord
				{
					ComponentId = id,
					Version = attached.LastEventId == default ? null : attached.LastEventId,
					Data = copier.Copy(model),
				});
				if (model is IComponentContainer container)
				{
					foreach (var facet in container.Components)
					{
						if (facet is not Link && facet is IIdentifiable<Guid> identified)
						{
							hanging.Add(new SnapshotRecord { ComponentId = identified.Id, Owner = id, Data = copier.Copy(facet), });
						}
					}
				}
			}
		}
		foreach (var link in _linksById.Values)
		{
			hanging.Add(new SnapshotRecord { ComponentId = link.LinkId, Owner = link.SourceId, Data = copier.Copy(link), });
		}
		roots.AddRange(hanging.OrderBy(x => x.Owner).ThenBy(x => x.ComponentId));
		return roots;
	}

	/// <summary>A detached copy of a live model: written and read back through SBX, so the copy holds exactly what a snapshot sends.</summary>
	sealed class DataCopier(ISbxSerializer serializer)
	{
		byte[] _buffer = new byte[16 * 1024];

		/// <summary>The SBX bytes of a model: two models with the same bytes hold the same data.</summary>
		public byte[] Write(object data)
		{
			byte[]? bytes = null;
			while (bytes is null)
			{
				var written = 0;
				if (TryWrite(data, ref written))
				{
					bytes = _buffer.AsSpan(0, written).ToArray();
				}
				else
				{
					_buffer = new byte[_buffer.Length * 2];
				}
			}
			return bytes;
		}

		public object Copy(object data)
		{
			object? copy = null;
			while (copy is null)
			{
				var written = 0;
				if (TryWrite(data, ref written))
				{
					var read = 0;
					serializer.Reset();
					copy = serializer.Deserialize<object>(_buffer.AsSpan(0, written), ref read)
						?? throw new InvalidOperationException($"InMemoryProjection: a {data.GetType().Name} read back as nothing.");
				}
				else
				{
					_buffer = new byte[_buffer.Length * 2];
				}
			}
			return copy;
		}

		bool TryWrite(object data, ref int pos)
		{
			var written = false;
			serializer.Reset();
			try
			{
				serializer.Serialize<object>(_buffer.AsSpan(), ref pos, data);
				written = true;
			}
			// By type, never through an exception filter: WASM AOT traps in a filter of a generic serializer path (#190).
			catch (SbxBufferTooSmallException)
			{
			}
			catch (IndexOutOfRangeException)
			{
			}
			catch (ArgumentOutOfRangeException)
			{
			}
			return written;
		}
	}
}

/// <summary>
/// Serves snapshots from the in-memory projections of an in-memory master (Contoso, the test simulator): the stream's projection
/// from the provider, cut at its cursor.
/// </summary>
public sealed class InMemoryStreamSnapshotSource(IProjectionProvider provider) : IStreamSnapshotSource
{
	public async Task<SnapshotCut?> CutAsync(Guid streamId, CancellationToken cancellationToken = default)
		=> await provider.GetAsync(streamId, cancellationToken) is InMemoryProjection projection
			? await projection.CutAsync(cancellationToken)
			: null;
}
