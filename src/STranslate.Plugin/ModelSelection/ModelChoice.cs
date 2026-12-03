namespace STranslate.Plugin.ModelSelection;

/// <summary>模型原始 ID 和识图能力提示。持久化及推理时使用 Id。</summary>
public sealed record ModelChoice(string Id, bool VisionUnknown = false)
{
    /// <inheritdoc/>
    public override string ToString() => Id;
}
