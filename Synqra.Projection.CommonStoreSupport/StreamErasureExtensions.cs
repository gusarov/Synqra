using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Synqra;

public static class StreamErasureExtensions
{
	/// <summary>
	/// Registers <see cref="StreamErasure"/>, keyed by <paramref name="serviceKey"/> when given (the key of the log, projection and
	/// replication endpoint it erases from). Register it on the master, after its log and projection.
	/// </summary>
	public static IServiceCollection AddStreamErasure(this IServiceCollection services, string? serviceKey = null)
	{
		if (serviceKey is null)
		{
			services.TryAddSingleton<StreamErasure>();
		}
		else
		{
			services.TryAddKeyedSingleton<StreamErasure>(serviceKey);
		}
		return services;
	}
}
