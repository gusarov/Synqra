using MongoDB.Driver;
using Synqra.AppendStorage;

namespace Synqra.Projection.MongoDb;

public sealed partial class MongoProjection : IStreamEraser
{
	/// <summary>
	/// Erases the stream's documents (roots, facets, links) on the <c>(_sid, …)</c> indexes and drops its tracked instances, under the
	/// stream's write gate: a write in flight commits first and is erased with the rest; a later one is refused by the log's tombstone.
	/// </summary>
	public async Task EraseStreamAsync(Guid streamId, CancellationToken cancellationToken = default)
	{
		await GateOf(streamId).RunAsync(async () =>
		{
			var deleted = await Components.DeleteManyAsync(Builders<MongoDB.Bson.BsonDocument>.Filter.Eq(StreamIdField, streamId), cancellationToken);
			ForgetTracked(streamId);
			return deleted.DeletedCount;
		});
	}

	/// <summary>Every instance tracked or pinned for the stream lets go: nothing of it answers in this process again.</summary>
	void ForgetTracked(Guid streamId)
	{
		foreach (var key in _byId.Keys.Where(k => k.Stream == streamId).ToArray())
		{
			_recent.Remove(key);
			if (_byId.TryRemove(key, out var entry) && entry.TryGetTarget(out var model))
			{
				_byModel.Remove(model);
			}
		}
	}
}
