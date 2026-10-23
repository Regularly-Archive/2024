# capture_screen 截图工具设计

> 状态：V0 已实现（2026-10-23 合入）
> 日期：2026-10-22 设计，2026-10-23 随实现修订
> 关联：`docs/tools/tool-result-lifecycle-design-v2.md`、`VisionTool`（read_image）

## 1. 背景与动机

当前视觉工具 `read_image` 要求用户预先准备图片（本地路径或 URL）。Agent 无法主动"看"屏幕，
在 GUI 调试、前端验证、"帮我看看这个界面"等场景下需要用户手动截图再粘贴，体验断裂。

`capture_screen` 内置工具：截取主显示器 → 落盘 PNG → 默认交视觉模型分析 → 返回文字描述。

## 2. 调研结论（2026-10-22）

跨平台截图**没有统一方案**，必须分平台实现：

| 平台 | 路径 | stdout 支持 | 主要障碍 |
|------|------|------------|---------|
| Windows | GDI `CopyFromScreen`（PowerShell + WinForms/Drawing，系统自带） | 不适用 | DPI 感知、外部进程编码 |
| macOS | `screencapture -x`（系统自带 CLI） | ❌ 必须落盘 | TCC 屏幕录制权限（首次需人工授权）；SSH/headless 不可用 |
| Linux X11 | `maim` / `scrot` / ImageMagick `import`（maim/import 支持 stdout） | 部分支持 | 工具不保证预装 |
| Linux Wayland | wlroots 系：`grim`；GNOME：`gnome-screenshot`；KDE：`spectacle` | grim 支持 stdout | portal 非 interactive 首次弹确认框；碎片化严重 |

- .NET 生态无成熟的纯托管跨平台截图库（screen_capture_lite 为 C++ 库，需分发原生二进制）。
  实现**零新增图像依赖**：Windows 复用系统 PowerShell，macOS/Linux 复用系统 CLI。
- Wayland 架构上禁止应用随意读屏，GNOME/KDE 依赖工具链是设计使然，非工具缺陷。
- macOS Sonoma 起截屏有常驻指示器，"静默截屏"时代结束。

## 3. 目标与非目标

### 目标

- G1：跨平台（Windows / macOS / Linux），核心库零新增图像依赖。
- G2：产物落盘（默认 temp 目录，`output` 参数可指定路径），不进会话目录、不进工作区抽象。
- G3：截图 → 视觉模型分析 → 文字描述为默认路径；`analyze=false` 时返回路径，
      由模型自行决定是否 `read_image` 回查。
- G4：接入权限体系：交互会话默认审批，AllowAlong 会话级持久化。
- G5：错误信息对 LLM 可行动（缺什么、怎么装、权限引导步骤）。

### 非目标（V0）

- 区域截图 / 窗口截图（只做主显示器全屏）。
- 多显示器选择、延迟截图（delay）。
- 连续帧 / 录屏。
- 直接进主对话的多模态消息（图像不进 LLM 上下文，仅文字描述进）。

## 4. 核心设计决策

### D1：命名 `capture_screen`

动词+宾语，与 `web_search` / `web_fetch` 风格一致。"screenshot" 暗示产物是一张图片本身，
而工具对 LLM 的可见产出是文字描述（+ 可回查的文件路径），`capture_screen` 语义更准确。

### D2：落盘 + `analyze` 可选（默认 true）

曾在设计期评估"内存字节、不落盘、截屏+分析强制一体"方案（沙箱友好）。
**拍板（元培，2026-10-23）：接受落盘**。落盘使 `analyze` 可拆分——截图成功即可交付路径，
分析只是默认附加动作；`analyze=false` 或视觉模型不可用时，模型仍可稍后 `read_image` 回查。
代价是 temp 目录残留截图文件（V0 接受，见 §10）。

- 视觉模型未配置：**不算错误**。返回"截图成功 + 提示配置视觉模型"，产物路径仍有效。
- 分析失败 / 空描述：同样降级为"截图成功 + 说明"，不整次报错。
  截图产物与分析解耦：分析是增强，不是交付物本身。

### D3：单服务分平台，复用 IShellExecutor

```
Vision/
  IScreenCaptureService.cs   CaptureAsync(outputPath, ct) → ScreenCaptureResult
  ScreenCaptureService.cs    三平台分支 + PNG IHDR 尺寸解析 + 引号转义
Tools/BuiltIn/
  CaptureScreenTool.cs       薄壳：参数解析 + 错误转换 + 视觉分析编排
```

- **复用 `IShellExecutor`**：截图是短命外部命令，服务内套 15s 超时（`CaptureTimeout`），
  不消耗 Shell 的 120s 全额预算；外部取消（OCE）照常传播。
- `ScreenCaptureResult { Success, FilePath, Width, Height, Backend, Error }`；
  `Backend` 记录实际后端（windows-gdi / screencapture / grim…）写入 footer 辅助排障。
- PNG 尺寸手解析 IHDR（偏移 16–23，大端），不加载图像库；失败为 null，不影响交付。

### D4：权限集成（已落实）

- **chat**：`AgentFactory` 的 `ToolPermissionHook` 名单含 `capture_screen`，
  交互会话默认审批；AllowAlways 走会话级持久化（`SessionToolPermissionStore`）。
- **run IPC**：`IpcPermissionHook` 对所有工具生效（仅放行 `ask_user`），自动覆盖，
  无应答 fail closed 到 Deny。
- **run 默认模式**：无审批 hook，与 bash 同待遇（无人值守语义）。
- **子 Agent**：白名单制（`definition.ToolNames`）天然排除，Definition 显式声明才可用。

## 5. 工具协议

```
工具名：capture_screen
参数：
  output   string, 可选。PNG 保存路径；默认 temp 目录 insighta-capture-{timestamp}.png。
  analyze  bool,   可选。截图后立即用视觉模型分析，默认 true。
  prompt   string, 可选。视觉模型的分析指令（仅 analyze=true 时使用）；
                   默认"请用中文尽可能详细地描述这张屏幕截图"。
返回：ToolResult.FromText(分析描述 + footer)
footer：[Screenshot: <path>, WxH, <KB> KB, backend: <name>]
```

`analyze=false` 或视觉不可用时返回截图路径与 `read_image` 使用提示。

## 6. 平台实现细节

### Windows（backend: windows-gdi）

- PowerShell 脚本：`Add-Type` WinForms/Drawing → `Screen.PrimaryScreen.Bounds` →
  `Graphics.CopyFromScreen` → `Bitmap.Save(png)`。经 `powershell.exe -NoProfile -NonInteractive` 执行。
- ⚠️ **顺序硬约束（V0 实弹验证）**：`SetProcessDPIAware()` 的 P/Invoke 必须先于
  WinForms/Drawing 程序集加载。顺序颠倒时调用静默无效（返回 True 但 Bounds 仍是 DPI
  虚拟化坐标，150% 缩放下丢 44% 像素且无报错）。脚本由单测锁定语句顺序，勿调整。
- 失败语义：exit ≠ 0 报 stderr 摘要；exit 0 但无产物 → "exited successfully but no PNG"。

### macOS（backend: screencapture）

- `screencapture -D 1 -x <path>`：`-D 1` 锁主显示器，`-x` 静音。
- **TCC 已知取舍**：未授权时部分版本 exit 0 但产物缺失/只有壁纸，无法程序化检测内容正确性。
  V0 只校验文件存在且非空；无产物时错误文案附授权引导
  （System Settings → Privacy & Security → Screen Recording）。"只有壁纸"场景 V0 不检测。

### Linux（backend: grim / gnome-screenshot / spectacle / scrot / maim / import）

- **Headless 快速失败**：`DISPLAY` 与 `WAYLAND_DISPLAY` 均缺失时不进探测链，
  直接报 NoDisplaySession（避免超时后才报错）。
- **一次探测**：`for c in <chain>; do command -v $c && echo $c; done`，命令刻意避开
  `\n` 与双引号，绕开执行器的转义链。
- **逐个回退**：探测到 ≠ 能跑（如装了 grim 但无 wlroots 合成器），单后端失败继续下一个，
  全败时聚合各后端 exit/stderr 摘要；探测链全空时报安装提示（含各工具名）。

## 7. 错误语义

错误统一走 `ToolResult.FromError`，**描述性自然语言文案**（不使用类别前缀标记），
每类错误自包含"原因 + 下一步动作"：

| 场景 | 文案要点 |
|------|---------|
| 服务未注册（非图形宿主） | "host did not register a screen capture service" |
| 无图形会话 | DISPLAY/WAYLAND_DISPLAY 均空 → headless 判定 + 说明 |
| macOS 无产物 | TCC 授权引导（System Settings 路径） |
| Linux 探测链全空 | 可安装工具清单（grim/gnome-screenshot/spectacle/scrot/maim/import） |
| Linux 全后端失败 | 逐后端 exit/stderr 聚合 |
| 服务超时 | "timed out after 15s" |

## 8. 实施状态

| 内容 | 状态 |
|------|------|
| 工具层（CaptureScreenTool）+ 服务层（ScreenCaptureService）三平台 | ✅ V0 |
| 权限集成（chat 审批 / IPC / 子 Agent 排除） | ✅ V0 |
| 单测 22 项（工具 9 + 服务 13：脚本顺序锁定、探测链回退、headless、TCC 文案） | ✅ |
| V0 实弹验证 | Windows ✅（含 DPI 缩放）；macOS / Linux 待真机 |
| Wayland portal 兜底（GNOME/KDE 非 interactive 场景） | 未做 |
| temp 截图清理策略 | 未做（§10） |

## 9. 测试策略

- 单测（平台无关）：`BuildWindowsScript` 语句顺序锁定；Linux 探测链解析、回退、
  headless 快速失败、无工具提示、全败聚合；`TryReadPngSize`；工具层参数形态
  （JsonElement bool）、默认路径、视觉降级分支、服务未注册错误。
- 平台真实行为（GDI 实拍、TCC、Wayland 合成器差异）无法 CI，走实机验证：
  - Windows：100%/150%/200% DPI 缩放截图尺寸正确（V0 已验证）；多显示器取主屏。
  - macOS：授权后正常；未授权时错误文案出现。
  - 装配：工具注册与服务注册双链（`AddBuiltInTools` + `AddBuiltInToolServices`），
    需实弹 `insighta chat` 调用一次（2026-09-20 教训：装配缺口单测测不出）。

## 10. 开放问题

1. temp 目录截图文件无清理机制，长期使用会累积——候选：会话结束清理 / 数量上限 / 按龄过期。
2. GNOME Wayland portal（`org.freedesktop.portal.Screenshot`）在非 interactive 场景
   会弹确认框，体验与自动化冲突——接入前需调研。
3. 4K 截图 PNG 可达 5–15MB，接近视觉模型上限时是否降采样（需图像处理依赖，V0 不做）。
4. `output` 路径由模型指定，宿主如需约束可写目录，需接 `IPathValidator`（V0 未接，
   默认路径落 temp，风险可控）。
