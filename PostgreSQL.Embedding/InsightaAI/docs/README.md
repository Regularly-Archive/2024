# InsightaAI 文档索引

`docs/` 按用途组织；项目愿景与当前待办保留在根目录。

| 区域 | 内容 |
| --- | --- |
| [VISION.md](VISION.md) | 项目愿景与阶段里程碑 |
| [TODO.md](TODO.md) | 当前工作队列与历史摘要 |
| [model-reasoning-configuration.md](model-reasoning-configuration.md) | 模型推理能力配置 schema 与内置支持矩阵 |
| [architecture/](architecture/) | Agent 架构、依赖注入、生命周期与 Invocation |
| [security/](security/) | 安全策略与调查记录 |
| [prompts/](prompts/) | Core Instructions 与 System Prompt 设计 |
| [memory/](memory/) | 长期记忆、索引和 Session Memory |
| [tools/](tools/) | 工具结果、进度、输入与用量设计 |
| [observability/](observability/) | Telemetry、Dashboard 与 OTel 约定 |
| [i18n/](i18n/) | CLI 国际化资源说明 |
| [references/](references/) | 外部研究、竞品与参考资料 |
| [archives/](archives/) | 已替代的历史设计 |

当前上下文用量事件（桌面用量环数据源）可从 [设计文档](architecture/context-usage-event-design.md) 开始；桌面模型选择与思考档位从 [交接说明](insighta-model-selection-handoff.md) 开始。LLM 思考控制已实施完成，实施记录与设计依据见 [交接手册](architecture/llm-reasoning-control-handoff.md)。

文档重组优先保留原文件名和 Git 历史。内容合并、命名精简与 TODO 瘦身作为后续独立工作，避免目录迁移与大规模内容重写混在同一变更中。
