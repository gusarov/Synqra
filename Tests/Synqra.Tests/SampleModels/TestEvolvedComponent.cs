namespace Synqra.Tests;

/// <summary>
/// A component that gained members in later schemas, as Quotaly's IconComponent did (2026.500 → 2026.873). Its last schema is
/// the one a hypothetical future build adds: the upgrade tests map the type at an earlier version to stand for an earlier build.
/// </summary>
// 9046: mode 9 (staging registry, pinned), family 0 (a plain domain model), local code 46; the node is all-zero because the id names a type.
[SynqraModel("C0DE0000-0000-8000-9046-000000000000")]
[Component(IsUnique = true)]
[Schema(2026.500, "1 Glyph string?")]
[Schema(2026.873, "1 Glyph string? IconKey string? IconId Guid")]
[Schema(2026.915, "1 Glyph string? IconKey string? IconId Guid Tint string?")]
public partial class TestEvolvedComponent : IComponent
{
	public partial string? Glyph { get; set; }

	public partial string? IconKey { get; set; }

	public partial Guid IconId { get; set; }

	public partial string? Tint { get; set; }
}
