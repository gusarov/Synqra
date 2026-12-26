namespace Synqra.Tests.SampleModels.Serialization;

[SynqraModel("C0DE0000-0000-8000-9051-000000000000")]
[Schema(2026.969, "1 Data ulong?")]
public partial class SampleFieldNullableULongModel
{
	public partial ulong? Data { get; set; }
}
