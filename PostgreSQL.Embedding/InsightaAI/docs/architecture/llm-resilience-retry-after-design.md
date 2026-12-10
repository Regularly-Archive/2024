# LLM Resilience：Retry-After 服从与 429 宽退避设计（#58）

> 2026-12-10 调研与拍板，同日按元培中立性反馈修正（v2）。前置调研：pi-coding-agent@1.7.0 bundle 一手源码、Polly v8 主线源码（RetryResilienceStrategy.cs）、dotnet/extensions v10.10.0（HttpRetryStrategyOptions.cs / RetryAfterHelper.cs）、MAF/MEAI/主流 Agent 框架对比、智谱错误码文档。TODO.md #58 为权威需求记录，本文档为技术方案。

## 0. 核心原则（元培 2026-12-10）：LLM API 层中立

**InsightaAI.LLM 的 Resilience 管线只表达 HTTP 标准语义**，不解析任何厂商的响应 body 结构、不引入厂商业务码、不为厂商语义扩展事件契约。理由：不同厂商返回的 payload 各不相同（智谱 `error.code`、OpenAI `error.type`、Gemini 另有结构），按厂商 payload 在通用层分流 = 每接一家污染一分。

第一版方案曾把智谱业务码分流（1302/1308 族）与事件字段扩展写进本设计，经元培指出后撤除——业务码知识属于 adapter 层或宿主层，不属于中立管线。见 §4"刻意不做"。

## 1. 现状（改动前）

`ServiceCollectionExtensions.ApplyLlmResilienceDefaults`（LLM 层唯一重试配置点，named HttpClient `LlmClient` + `AddStandardResilienceHandler`）：

| 项 | 现值 |
|---|---|
| MaxRetryAttempts | 2（3 次尝试） |
| 内置退避 | Delay=10s，Exponential，UseJitter=true，MaxDelay=60s |
| ShouldHandle | HttpRequestException + 408/429/500/502/503/504 |
| Retry-After | 已尊重（标准头 Delta/Date），`ShouldRetryAfterHeader=false` + 自实现 DelayGenerator，**cap 60s** |
| retry-after-ms | ❌ 不解析 |
| OnRetry 日志 | Warning，格式 `{RetryDelay:ss\.fff}s`（**bug：>59s 显示为 00.000**——TimeSpan custom format "ss" 只输出秒组件） |

Circuit Breaker：FailureRatio 0.5 / MinimumThroughput 20 / Break 15s，只计 transport + 5xx（429 不计入，2026-10-03 事故调定，不动）。

## 2. Polly v8 源码事实（方案依据）

1. **DelayGenerator 覆盖一切**（`RetryResilienceStrategy.ExecuteCore`）：内置退避（含 jitter、MaxDelay cap）先算，DelayGenerator 非 null 有效返回值直接覆盖——**不受 jitter、不受 MaxDelay**。服务器说等多久就精确等多久。
2. **`RetryAfterHelper` 只解析标准 `Retry-After`**（Date/Delta），date 在过去归零。`retry-after-ms` 须自读 `TryGetValues`。
3. **`ShouldHandle` 对每个 outcome 调用（含 200）**——在本管线内不做 body 解析（中立原则），此约束自然满足。
4. OnRetry 在延迟确定后调用（args.RetryDelay = 最终生效值）。
5. `HttpRetryStrategyOptions.ShouldRetryAfterHeader=true` 的默认实现就是占用 DelayGenerator——自设 DelayGenerator 必须保持它为 false（现有顺序正确：先 false 后 generator）。

## 3. 拍板记录（元培 2026-12-09/10）

1. **Retry-After / retry-after-ms：纯服从服务器，无上限**。实弹观察真实头值后再议防护。
2. **MaxRetryAttempts 提升到 5**（6 次尝试，全局——5xx/网络错误同样 5 次，内置退避总等待 ~190s；观察后不合理再调）。
3. **429 无头宽退避曲线：30/60/120/240/300s**（总等待 750s ≈ 12.5 分钟，跨过分钟级限流窗口）。
4. **409 白名单：暂不加**（2026-12-10 修正：实测未出现、端点语义未知，观察到再加）。

## 4. 刻意不做（中立性边界）

| 项 | 处置 | 重新评估条件 |
|---|---|---|
| 智谱业务码分流（1302/1305 重试、1308 族/1309 族/1113 不重试） | ❌ 不做 | 真实频率出现且代价可证（配额耗尽白等 ~12.5 分钟），且多家厂商均有类似需求时，引入可插拔的 transient-error probe 接口（接口中立、厂商实现在外层注册） |
| ErrorEvent / AgentErrorEvent 加业务码字段 | ❌ 不做 | 同上；错误 message 已原样含响应 body（DefaultLlmClient 拼 errorBody），用户可读 |
| LlmErrorInspector 辅助类 | ❌ 取消（v1 设计），头解析内联 DelayGenerator | —— |
| 409 白名单 | ❌ 暂缓 | 实测端点出现 409 且语义为瞬态锁冲突 |
| 跨模型自动 fallback / 主动节流 / 无限重试 | ❌ 不做 | —— |

已知局限记录：智谱配额耗尽（1308 族，`next_flush_time` 小时级起步）在无分流情况下会走满 5 次重试（~12.5 分钟）后 Failed——代价是延迟失败而非错误处置错误，错误 message 中的人话指引（"您的限额将在 X 重置"）始终可见。

## 5. 方案（v2，全部改动集中在 `ApplyLlmResilienceDefaults`）

```csharp
retry.MaxRetryAttempts = 5;
retry.ShouldHandle = ...（现有白名单不变，不加 409、不读 body）

retry.DelayGenerator = args =>
{
    var response = args.Outcome.Result;
    if (response is null) return ValueTask.FromResult<TimeSpan?>(null);

    // ① retry-after-ms（毫秒，非标准头，Anthropic/OpenAI 实际约定）——精确服从；
    //    InvariantCulture 解析 + TimeSpan.MaxValue 上限 guard（防 "1e15"/"Infinity" 溢出逃逸）
    if (response.Headers.TryGetValues("retry-after-ms", out var msValues)
        && double.TryParse(msValues.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0)
        return ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(ms));

    // ② 标准 Retry-After（Delta / Date）——精确服从；Date 在过去为失效指导，穿透到 ③/④
    var retryAfter = response.Headers.RetryAfter;
    var delay = retryAfter?.Delta
        ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
    if (delay is { } wait && wait > TimeSpan.Zero)
        return ValueTask.FromResult<TimeSpan?>(wait);   // 无 cap：纯服从（Polly 不加 jitter 不 cap）

    // ③ 429 无头：宽退避 30·2ⁿ cap 300s（30/60/120/240/300）
    if (response.StatusCode == HttpStatusCode.TooManyRequests)
        return ValueTask.FromResult<TimeSpan?>(
            TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, args.AttemptNumber), 300)));

    // ④ 其余（1305/5xx/网络）：null → 内置 10s 指数退避
    return ValueTask.FromResult<TimeSpan?>(null);
};
```

- 现有 cap 60s 移除（拍板①）；DelayGenerator 内联实现（无新类型）。
- OnRetry 日志格式修复：`{RetryDelay:ss\.fff}s` → `{DelaySeconds:0.###}s`（args.RetryDelay.TotalSeconds）。

## 6. 测试策略

- Resilience 管线集成（primary handler 注入假响应）：retry-after-ms / Retry-After Delta / Retry-After Date（含过去时间）/ 无头 429 宽退避值序列 / 非 429 fallback / 200 不触发。
- 服从精度：DelayGenerator 返回值不被 jitter/cap（>60s 的 Retry-After 原样等待）。
- OnRetry 日志：>59s 延迟渲染正确。
- 全量五项目 + lint 门禁。
- 实弹：真实限流或 magpie 模拟 429，观察日志等待序列与最终恢复。

## 7. SSE finish_reason：刻意不做（元培 2026-12-10 拍板）

智谱流式推理中途异常终止时不返回错误码，而在 `finish_reason` 带异常原因（厂商文档明示）。但该枚举值是**厂商特有语义**（OpenAI 的 `stop/length/tool_calls`、Anthropic 的 `stop_reason`、智谱自有枚举互不相同）——在通用层识别异常 finish_reason 必然引入厂商判断，违反 §0 中立原则，与业务码分流撤除同理。**不做**；流式中途异常按各 adapter 现有语义处理，保持 LLM 层中立。
