using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using System.Collections.Concurrent;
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
		if (typeof(T) == typeof(Event)) // metadata is kept beside the event log, not beside whichever storage came first
		{
			services.TryAddSingleton<IMetadataStorage>(sp =>
			{
				var log = sp.GetRequiredService<IAppendStorage<T, TKey>>();
				return log as IMetadataStorage ?? throw new InvalidOperationException($"The event log's storage, {log.GetType().Name}, keeps no metadata: it does not implement IMetadataStorage. Register an IMetadataStorage of your own, or an IEventReplicationStateStore that needs none.");
			});
		}
		return services;
	}

	private class InMemoryAppendStorage<T, TKey> : IAppendStorage<T, TKey>, IMetadataStorage
		where T : class
		where TKey : notnull, IComparable<TKey>
	{
		private readonly Func<T, TKey> _getKey;
		private readonly SortedDictionary<TKey, T> _data;
		private readonly ConcurrentDictionary<string, object> _metadata = new();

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

		public Task<T> GetAsync(TKey key, CancellationToken cancellationToken = default)
		{
			return Task.FromResult(_data[key]);
		}

		public ValueTask<TValue?> ReadMetadataAsync<TValue>(string path, CancellationToken cancellationToken = default)
			where TValue : class
		{
			return ValueTask.FromResult(_metadata.TryGetValue(path, out var value) ? (TValue?)value : null);
		}

		public ValueTask WriteMetadataAsync<TValue>(string path, TValue value, CancellationToken cancellationToken = default)
			where TValue : class
		{
			_metadata[path] = value;
			return ValueTask.CompletedTask;
		}
	}
}
