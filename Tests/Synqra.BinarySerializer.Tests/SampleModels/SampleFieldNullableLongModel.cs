namespace Synqra.Tests.SampleModels.Serialization;

[SynqraModel("C0DE0000-0000-8000-9050-000000000000")]
[Schema(2026.969, "1 Data long?")]
public partial class SampleFieldNullableLongModel
{
	public partial long? Data { get; set; }
}
