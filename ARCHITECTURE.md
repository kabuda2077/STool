# STool v2 Architecture & Engineering Guide

> 本文定义 STool v2 的技术栈、4 层解耦结构、核心模块设计、Windows 底层避坑硬约束及测试策略。

---

## 1. 技术栈与目录规划

- **运行时与框架**：`.NET 10 (C#)`、`net10.0-windows`（桌面端平台层与浮层） / `net10.0`（纯内核层）
- **桌面 UI**：**Avalonia UI**（Skia `AngleEgl` GPU 硬件加速 + `LowLatencyDxgiSwapChain` 组合 + `64 MB` Skia GPU 缓存上限 + 窗口关闭即销毁合成目标并退订长生命周期 ViewModel 事件，兼顾高刷屏原生满帧流畅度与 0 窗口托盘常驻 `0 ms/s` 空转）
- **MVVM 与依赖注入**：`CommunityToolkit.Mvvm` + `Microsoft.Extensions.DependencyInjection`
- **Win32 / WinRT 互操作**：`Microsoft.Windows.CsWin32`（强类型源生成 P/Invoke，杜绝手写错误结构与 64 位截断）
- **存储与检索**：SQLite + FTS5（`Microsoft.Data.Sqlite`）
- **局域网服务端**：内嵌 **ASP.NET Core Kestrel Minimal API + SSE**（零 UAC `netsh urlacl` 依赖）

```text
STool.sln
├── Directory.Build.props          # 统一 TargetFramework、Nullable、ImplicitUsings、警告策略
├── Directory.Packages.props       # Central Package Management (CPM)
├── src/
│   ├── STool.Core/                # 纯业务内核（零 UI、零 Win32 引用）
│   ├── STool.Platform.Windows/    # Win32/WinRT 平台适配层（热键/托盘/剪贴板/抓屏/本地 OCR）
│   ├── STool.Overlay/             # 独立轻量 GPU 截图、标注、原位译文与钉图浮层
│   └── STool.App/                 # Avalonia 桌面应用、设计系统组件库、各工具 View/ViewModel
└── tests/
    └── STool.Core.Tests/          # 高信噪比核心逻辑、协议、安全与存储单元测试
```

---

## 2. 分层职责与边界

### 2.1 `STool.Core`（纯内核，可独立测试）
- **PortablePaths & 配置管理**：所有运行数据固定在程序同级 `Data/` 目录；`config.json` 采用 **`.tmp → File.Replace(.bak)` 原子写入**（仅 JSON 损坏时回退 `.bak`，临时 IO 占用绝不覆盖有效配置）。
- **凭据加密**：便携 AES-256-GCM（密钥存 `Data/secure.key`）；密钥缺失时保留密文并显式告警，**绝不静默清空配置**。
- **解耦 AI 连接与客户端**：
  - `AiConnectionProfile`（独立凭据/BaseUrl/翻译模型/视觉模型）与功能绑定（`OcrConnectionId` / `TranslationConnectionId`）彻底解耦，零旧版 4 槽位复用字段。
  - 统一 OpenAI 兼容 HTTP 弹性层：自动 `Trim()` Key；兼容 `400` 与代理常见的 `422` 参数降级；支持 **SSE 流式响应** 与 `CancellationToken` 实时中止；保留真实简明错误摘要（`401/403/429/超时`）并写入诊断日志；配置变更即刷新客户端缓存。
- **翻译与 OCR 管道**：
  - 文本翻译：`Bing / Edge` 免费接口（识别异常 HTML/验证码响应，限速并发 + 轻量重试）+ `AI 翻译`（流式）；按 UTF-8 字节与字符双限自动分段。
  - 语种识别：先判定日文假名/韩文谚文，再判中英占比，避免中英混排与日文汉字误判。
  - 截图文字识别：支持 `Windows 本地 OCR`（离线零配置）与 `AI 视觉`（后台线程裁剪、最大边 `1920px` 缩放并编码高质 JPEG 上传，自动识别 MIME 类型，编码异常回退 PNG）。
  - 截图原位翻译单一链路：本地 OCR 坐标 → 若已配 AI 则一步去噪合段并翻译，否则轻合段交 Bing；**鉴权/额度/网络等致命错误立即终止，严禁多级盲目降级造成连环撞墙**。
- **剪贴板存储（SQLite FTS5）**：文本/图片/文件元数据与全文索引（FTS5 + CJK `LIKE` 混合检索）、重复内容置顶去重、按非收藏上限（默认 1000）自动修剪、单图 20MB 内部上限、原图磁盘管理与有界 LRU 后台异步缩略图解码缓存。**数据库损坏时仅备份并降级禁用剪贴板，绝不自动新建空库**（防止孤儿清理误删磁盘历史图片）。
- **内嵌 Kestrel 局域网传输服务**：
  - Minimal API + SSE 实时状态推送（告别手机端轮询），内嵌编译期静态资源提供手机端伴侣 Web 页。
  - 生命周期按需启停（无手动停止按钮）：打开局域网窗口自动启动服务；关闭窗口时，空闲则立即停止释放端口；存在活跃传输（`发送中 / 接收中`）则隐藏窗口后台续传并在全部完成后自动停止（`Alt+4` 可随时唤回）；仅有未开始的 `待接收` 队列则清空待发队列并立即停止。
  - 发送策略：单文件直传；多文件（≥ 2）或文件夹通过 Kestrel **Store 模式（免压缩）零临时盘流式输出 `.zip`**，同时支持手机端展开逐文件单独下载。
  - 保留全部局域网安全加固：过滤 VPN/WSL/Docker 虚拟网卡、Host/Origin/CSRF 校验、IP 绑定会话、6 位配对码与记住设备（可吊销）、URL 路径穿越与符号链接防护、QR 一次性令牌置 `#hash` 并立刻擦除、支持手机多线程 `Range` 下载进度合并、下载完成后短暂宽限期与空闲超时、取消返回非 `2xx`（如 `499`）。

### 2.2 `STool.Platform.Windows`（Win32 / WinRT 隔离层）
- **单实例与自启**：便携命名互斥锁 + 唤醒已有实例打开设置（跨权限隔离安全退出）；开机自启附带 `--silent` 参数静默驻留托盘不弹窗，便携目录移动后自动更新；`Data/` 不可写时报错退出并释放锁。
- **全局热键（`RegisterHotKey`）**：高优先级同步响应；注册失败显式反馈；**严禁对 64 位 `IntPtr` 做有符号 `ToInt32()` 强转**。
- **剪贴板监听与读写隔离**：
  - 监听读线程与写入线程拆分为**独立专用 STA 线程**，严禁在 UI 线程读取剪贴板；专用 STA 重试等待严禁使用 `await Task.Delay`（会切回 MTA 导致 COM 异常）。
  - 自写入通过自定义剪贴板格式标签精准去重（拒绝脆弱的时间窗过滤）。
  - 隐私格式（`ExcludeClipboardContentFromMonitorProcessing`、`Clipboard Viewer Ignore`、`CanIncludeInClipboardHistory`）严格 **fail-closed**；过滤空白占位图与排除进程。
- **后台极速抓屏**：在后台线程通过预分配复用的 `CreateDIBSection` 缓冲执行全虚拟桌面抓帧（`BitBlt`），空闲 3 分钟自动释放缓冲兼顾连拍响应与长期静默内存。
- **Windows 本地 OCR（`Windows.Media.Ocr`）**：自动择优已安装语言包；超 `MaxImageDimension`（2600px）自动等比缩放识别并还原物理坐标；0 行识别结果不视为成功（允许按配置回退或提示）；不永久缓存 `null` 引擎。

### 2.3 `STool.Overlay`（独立 GPU 截图与钉图浮层）
- **防僵尸与防焦点丢失铁律**：
  1. 窗口成功初始化并 `Show()` 后才登记活跃状态，任何异常路径强制清理并复位。
  2. 在热键响应链内正确获取前台激活权限并校验 `GetForegroundWindow()`；截图激活期间挂载临时低级键盘钩子（`WH_KEYBOARD_LL`）提供**全局 `Esc` 兜底**，确保无论前台焦点是否在截图窗，按 `Esc` 100% 立即退出。
  3. 对话框（保存 PNG）必须绑定正确 Owner，取消保存完整恢复选区与标注。
  4. 以物理像素坐标系计算选区、窗口吸附、放大镜取色与无损合成输出（当前采用单覆盖窗跨虚拟桌面方案，单屏与同缩放多屏像素精确对齐；若未来有不同缩放比混合多屏需求，可按显示器拆分多覆盖窗）。

### 2.4 `STool.App`（Avalonia 桌面应用）
- 集中维护 [DESIGN.md](DESIGN.md) 对应的 `Tokens.axaml`、`Icons.axaml`（Lucide `StreamGeometry`）及 ~12 个核心原子控件。
- 最小化系统托盘菜单（仅 `设置` / `退出 STool`），隐藏托盘图标后可通过 `Alt + 5` 或重复启动 `STool.exe` 唤出设置。
- 退出与系统关机安全：所有常驻隐藏窗放行 `OSShutdown`/`ApplicationShutdown`，挂载全局未处理异常落盘（`Data/logs/`），优雅退出同步完成 Kestrel 停服与 SQLite WAL Checkpoint。

---

## 3. 测试与文档治理

- **高信噪比测试策略**：`tests/STool.Core.Tests` 聚焦配置原子读写与加密、AI 协议降级与流式解析、语种识别与分段、SQLite FTS5 与防误删策略、Kestrel 局域网鉴权/路径安全/流式 ZIP 打包；**不编写脆弱的像素比对或控件内部私有字段 UI 测试**。
- **文档治理**：仓库仅长期维护 `README.md`、`ARCHITECTURE.md`、`DESIGN.md` 三份活文档，功能或设计变更同步更新对应章节。
