using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using System.Runtime.CompilerServices;

namespace Synqra.AppendStorage.InMemory;

public static class InMemoryAppendStorageExtensions
{
	public static IHostApplicationBuilder AddAppendStorageInMemory<T, TKey>(this IHostApplicationBuilder hostBuilder, Func<T, TKey> getKey)
		where T : class
		where TKey : notnull, IComparable<TKey>
	{
		hostBuilder.Services.AddAppendStorageInMemory(getKey);
		return hostBuilder;
	}

	public static IServiceCollection AddAppendStorageInMemory<T, TKey>(this IServiceCollection services, Func<T, TKey> getKey)
		where T : class
		where TKey : notnull, IComparable<TKey>
	{
		services.TryAddKeyedSingleton<Func<T, TKey>>("Synqra.AppendStorage.InMemory", getKey);
		services.TryAddSingleton<IAppendStorage<T, TKey>, InMemoryAppendStorage<T, TKey>>();
		return services;
	}

	private class InMemoryAppendStorage<T, TKey> : IAppendStorage<T, TKey>, IStreamEraser, IErasedStreams
		where T : class
		where TKey : notnull, IComparable<TKey>
	{
		private readonly Func<T, TKey> _getKey;
		private readonly SortedDictionary<TKey, T> _data;
		private readonly HashSet<Guid> _erased = new();

		public InMemoryAppendStorage([FromKeyedServices("Synqra.AppendStorage.InMemory")] Func<T, TKey> getKey)
		{
			_getKey = getKey;
			// Guid keys order by their bytes: v7 time order, the wire's and Mongo's order, the same on every target
			_data = typeof(TKey) == typeof(Guid)
				? new SortedDictionary<TKey, T>((IComparer<TKey>)Comparer<Guid>.Create((a, b) => a.CompareBigEndian(b)))
				: typeof(TKey) == typeof((Guid, Guid))
					? new SortedDictionary<TKey, T>((IComparer<TKey>)Comparer<(Guid, Guid)>.Create((a, b) => a.Item1.CompareBigEndian(b.Item1) is var first && first != 0 ? first : a.Item2.CompareBigEndian(b.Item2)))
					: new SortedDictionary<TKey, T>();
		}

		public Task AppendAsync(T item, CancellationToken cancellationToken = default)
		{
			lock (_data)
			{
				_data.Add(_getKey(item), item);
			}
			return Task.CompletedTask;
		}

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync()
		{
			return ValueTask.CompletedTask;
		}

		public async IAsyncEnumerable<T> GetAllAsync(TKey? from = default, [EnumeratorCancellation] CancellationToken cancellationToken = default)
		{
			KeyValuePair<TKey, T>[] data;
			lock (_data)
			{
				data = _data.ToArray();
			}
			var hasCursor = from is not null && !Equals(from, default(TKey));
			foreach (var item in data.SkipWhile(x => hasCursor && _data.Comparer.Compare(x.Key, from!) <= 0))
			{
				yield return item.Value;
			}
		}

		/// <summary>Drops every item keyed under the stream: a (stream, sequence) key's first part. Other keys have no stream to erase.</summary>
		public Task EraseStreamAsync(Guid streamId, CancellationToken cancellationToken = default)
		{
			if (typeof(TKey) != typeof((Guid, Guid)))
			{
				throw new NotSupportedException($"In-memory storage keyed by {typeof(TKey).Name} has no stream to erase.");
			}
			lock (_data)
			{
				foreach (var key in _data.Keys.Where(k => ((ValueTuple<Guid, Guid>)(object)k).Item1 == streamId).ToArray())
				{
					_data.Remove(key);
				}
			}
			return Task.CompletedTask;
		}

		public Task<bool> IsErasedAsync(Guid streamId, CancellationToken cancellationToken = default)
		{
			lock (_erased)
			{
				return Task.FromResult(_erased.Contains(streamId));
			}
		}

		public Task MarkErasedAsync(Guid streamId, CancellationToken cancellationToken = default)
		{
			lock (_erased)
			{
				_erased.Add(streamId);
			}
			return Task.CompletedTask;
		}

		public Task<T> GetAsync(TKey key, CancellationToken cancellationToken = default)
		{
			return Task.FromResult(_data[key]);
		}
	}
}
