using Synqra.AppendStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Synqra;

/// <summary>
/// The host's one way to erase a stream completely (docs/model.md §11): the stream is tombstoned in its log first, so nothing
/// writes it again; then every party that holds it lets go: the replication endpoint tells its subscribers and stops serving it,
/// the projection drops its documents and tracked instances, the projection provider its cached projection, and the log its events.
/// Idempotent: erasing an absent stream, or one erased already, succeeds; a run that failed part way is finished by running it again.
/// A party that holds the stream and cannot erase it fails the erase (<see cref="NotSupportedException"/>), never skips it.
/// </summary>
public sealed class StreamErasure
{
	readonly IEventLog _log;
	readonly IProjection? _projection;
	readonly IProjectionProvider? _provider;
	readonly IStreamEraser[] _erasers;
	readonly List<IStreamEraser> _enlisted = [];
	readonly object _enlistedGate = new();

	public StreamErasure(
		  [FromKeyedServices] IEventLog log
		, [FromKeyedServices] IEnumerable<IStreamEraser> erasers
		, [FromKeyedServices] IProjection? projection = null
		, [FromKeyedServices] IProjectionProvider? provider = null
		)
	{
		_log = log;
		_erasers = erasers.ToArray();
		_projection = projection;
		_provider = provider;
	}

	/// <summary>Whether the stream was erased, by its log's tombstones.</summary>
	public Task<bool> IsErasedAsync(Guid streamId, CancellationToken cancellationToken = default)
		=> _log is IErasedStreams erased ? erased.IsErasedAsync(streamId, cancellationToken) : Task.FromResult(false);

	/// <summary>
	/// Erases the stream: its tombstone, then the endpoint and every other enlisted party, the projection (under its write gate, so a
	/// write in flight lands first and is erased with the rest), the provider's cached projection, the registered erasers, and last
	/// the log's events (an event a write in flight appended is gone with them).
	/// </summary>
	/// <exception cref="NotSupportedException">The log keeps no tombstones, or a party holding the stream cannot erase it.</exception>
	public async Task EraseStreamAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		if (streamId == default)
		{
			throw new ArgumentException("A non-default stream id is required.", nameof(streamId));
		}
		if (_log is not IErasedStreams tombstones || _log is not IStreamEraser logEraser)
		{
			throw new NotSupportedException($"{_log.GetType().Name} cannot erase a stream: it keeps no tombstones or cannot drop one stream's events.");
		}
		await tombstones.MarkErasedAsync(streamId, cancellationToken);
		IStreamEraser[] enlisted;
		lock (_enlistedGate)
		{
			enlisted = [.. _enlisted];
		}
		foreach (var party in enlisted)
		{
			await party.EraseStreamAsync(streamId, cancellationToken);
		}
		if (_projection is not null)
		{
			await RequireEraser(_projection).EraseStreamAsync(streamId, cancellationToken);
		}
		if (_provider is not null)
		{
			await RequireEraser(_provider).EraseStreamAsync(streamId, cancellationToken);
		}
		foreach (var eraser in _erasers)
		{
			await eraser.EraseStreamAsync(streamId, cancellationToken);
		}
		await logEraser.EraseStreamAsync(streamId, cancellationToken);
	}

	/// <summary>
	/// Enlists a party that holds streams at run time (the replication endpoint and its connections); disposing the result
	/// withdraws it. Enlisted parties run right after the tombstone, before the stores.
	/// </summary>
	public IDisposable Enlist(IStreamEraser party)
	{
		lock (_enlistedGate)
		{
			_enlisted.Add(party);
		}
		return new Enlistment(this, party);
	}

	void Withdraw(IStreamEraser party)
	{
		lock (_enlistedGate)
		{
			_enlisted.Remove(party);
		}
	}

	IStreamEraser RequireEraser(object holder)
		=> holder as IStreamEraser ?? throw new NotSupportedException($"{holder.GetType().Name} holds streams and cannot erase one.");

	sealed class Enlistment(StreamErasure erasure, IStreamEraser party) : IDisposable
	{
		public void Dispose() => erasure.Withdraw(party);
	}
}
