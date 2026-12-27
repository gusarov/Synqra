using Synqra;

namespace PackageConsumer;

[SynqraModel("0be3ffc9-f883-494e-a87a-aa52c5d03a0c")]
[Schema(2026.975, "1 Title string? Count long")]
public partial class ConsumerNote : IComponentContainer
{
	public partial string? Title { get; set; }

	public partial long Count { get; set; }
}
