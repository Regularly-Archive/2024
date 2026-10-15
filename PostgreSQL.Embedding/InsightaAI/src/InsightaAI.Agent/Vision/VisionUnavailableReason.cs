namespace InsightaAI.Agent.Vision;

/// <summary>
/// 视觉能力不可用的宿主解释。未注册 <see cref="IVisionService"/> 时由 read_image 透出，
/// 用于区分「未配置视觉模型」与「主模型显式非多模态、已拒绝 fallback」等情况
/// （模型管理设计 §3.5 / 验收 18）。
/// </summary>
public sealed record VisionUnavailableReason(string Message);
