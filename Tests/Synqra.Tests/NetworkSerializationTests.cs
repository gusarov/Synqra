using Microsoft.Extensions.DependencyInjection;
using Synqra.BinarySerializer;
using TUnit.Assertions.Extensions;

namespace Synqra.Tests;

/// <summary>
/// The replication's SBX framing reuses its serializers: each frame resets one to its snapshot. It built three new ones per frame,
/// every type mapped again, which held a warm browser's backlog to ~140 events a second on prod (Quotaly WI 525).
/// </summary>
public class NetworkSerializationTests
{
	[Test]
	public async Task Should_build_no_serializer_per_frame()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSbxSerializer();
		var factory = new CountingFactory(services.BuildServiceProvider().GetRequiredService<ISbxSerializerFactory>());
		var network = new SbxNetworkSerializationService(factory);
		var built = factory.Created;

		for (var i = 0; i < 50; i++)
		{
			var sent = new CatchUpRequest { RequestId = Guid.NewGuid() };
			var frame = network.Serialize<TransportOperation>(sent, new byte[4096]);
			var read = (CatchUpRequest)network.Deserialize<TransportOperation>(frame);
			await Assert.That(read.RequestId).IsEqualTo(sent.RequestId);
		}

		await Assert.That(factory.Created - built).IsEqualTo(0);
	}

	/// <summary>A factory that counts what it builds.</summary>
	sealed class CountingFactory(ISbxSerializerFactory inner) : ISbxSerializerFactory
	{
		public int Created { get; private set; }

		public ISbxSerializer CreateSerializer()
		{
			Created++;
			return inner.CreateSerializer();
		}
	}
}
