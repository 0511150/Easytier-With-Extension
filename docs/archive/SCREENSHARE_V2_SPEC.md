# 屏幕共享 2.0 改造规格

适用范围：只改跨平台版 `Easytier_Extension_CrossPlatform`（原项目不动）。本文是实现代理的唯一依据；与 `CROSS_PLATFORM_SPEC.md` 冲突时以本文为准（仅限屏幕共享与 viewport 相关部分）。

## 1. 需求（用户确认）

1. **只用 H.265，观看端只用硬件解码。** 去掉 H.264 与编解码协商、去掉一切软件解码回退；编码端同样只用 H.265 硬件编码器（现有策略本来就不做 H.265 软件编码）。不支持时给出明确中文提示，不静默降级。
2. **远控只支持“使用主控端鼠标”。** 共享画面里不再画入远端光标；光标位置与形状单独发送。主控方在画面上看到的是自己的系统光标，形状跟随远端（文本 I 形、调整大小箭头等）；只看不控的观众在画面上叠加绘制远端光标。界面说明文字：“使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。”
3. **独立窗口。** 观看时双击画面弹出独立窗口；远控时双击要发给远端，改用工具栏按钮弹出（按钮在观看时也可用）。独立窗口里再双击（未远控时）或点“收回到页面”回到页面；关闭独立窗口也回到页面。
4. **码率观看端可选，共享端默认 8 Mbps。** 共享端设置页去掉码率选项；每次开始共享从 8 Mbps 起，观看端在工具栏选择后实时生效（不断开观众）。
5. **分辨率由共享端决定。** 共享端的分辨率预设保持现状；观看端没有分辨率选项，只做等比缩放显示（不提供 1:1 原尺寸）。观看窗口大小、缩放、观众数量都不影响编码分辨率。

## 2. 版本与兼容

- 屏幕共享插件版本 **2.0.0**，`min_host_version` **2.0.0**（依赖第 4 节新增的宿主能力）。
- 网络协议版本 **2**：`hello` 与 `welcome` 都带 `proto: 2`。
  - 共享端收到不带 `proto >= 2` 的 `hello`：先发 `{"type":"error","message":"对方的屏幕共享插件版本过旧，请升级到 2.0 或更高版本。"}` 再断开。
  - 观看端收到不带 `proto >= 2` 的 `welcome`：断开并提示“对方的屏幕共享插件版本过旧（需要 2.0 或更高版本）。”
- 插件仍要能在缺少新能力的宿主上降级运行：`UiGetViewportHostResult.Features` 不含 `popout` 时隐藏“独立窗口”按钮、双击无动作；不含 `cursor` 时不发 `ui.viewportCursor`。

## 3. 屏幕共享协议 v2（TCP 39600 按行 JSON，UDP 39601）

`ControlMsg` 新增字段（snake_case，null 不序列化）：`proto`、`message`、`bitrate_mbps`、`shape_id`、`hotspot_x`、`hotspot_y`、`png`、`visible`（`width`/`height`/`x`/`y` 复用已有字段）。

| 方向 | type | 字段 | 说明 |
|---|---|---|---|
| 观→共 | `hello` | `viewer_name, udp_port, proto=2` | 不再发 `codecs`；共享端忽略旧的 `codecs` 消息 |
| 共→观 | `welcome` | `session_id, width, height, fps, codec="hevc", allow_control, controller_busy, proto=2, bitrate_mbps` | |
| 共→观 | `error` | `message` | 拒绝连接或致命错误，随后断开；观看端显示 message |
| 观→共 | `set_bitrate` | `bitrate_mbps` | 只接受 2/4/8/12/16/20，其他值忽略；任何观众都可以改，最后一次生效 |
| 共→观 | `bitrate_state` | `bitrate_mbps` | 码率变化后广播给全部观众（含发起者），各观众工具栏同步显示 |
| 共→观 | `cursor_shape` | `shape_id, width, height, hotspot_x, hotspot_y, png` | 每个形状对每位观众只发一次；png 为 RGBA PNG 的 base64；宽高 1–256；`shape_id >= 1` |
| 共→观 | `cursor` | `x, y, visible, shape_id` | x/y 为相对**编码画面（含黑边）**的 0–1 坐标，与观看端发出的 `mouse` 坐标同一坐标系；仅在变化时发送，最多 60 次/秒；`welcome` 后立即补发一次；`shape_id = 0` 表示“用观看端本机默认箭头” |
| 其余 | `pli`、`mute`、`acquire_control`、`release_control`、`mouse`、`key`、`video_config`、`control_policy`、`control_result` | 不变 | `video_config.codec` 恒为 `"hevc"` |

- UDP 视频包只用类型 `0x03`（H.265）；观看端忽略其他视频包类型。音频包不变。
- 关键帧：新观众 welcome 后、收到 `pli` 时都要尽快出关键帧。Unix 编码器（ffmpeg 子进程）若收到关键帧请求后 1 秒内没有输出任何新帧（如 macOS avfoundation 静止画面不出帧），重启编码子进程以产生 IDR（不计入编码器失败）。

## 4. 宿主新增能力（Contracts / HostCore / App）

### 4.1 IPC 契约（`IpcMethods.cs`、`JsonRpcModels.cs`）

- `UiGetViewportHostResult.Features`（`features`，`string[]`，可缺省）：2.0 宿主返回 `["popout","cursor"]`（hwnd 与 shared_memory 两种模式都支持 `popout`；`cursor` 只对 shared_memory 有意义，hwnd 模式由插件自绘，宿主仍返回 `cursor` 无妨）。常量类 `ViewportFeatures { Popout="popout", Cursor="cursor" }`。
- 请求 **`ui.setViewportPopout`**（插件→宿主）：参数 `UiSetViewportPopoutParams { menu_id, popped_out (bool), title (string?, ≤120 字，去掉控制字符) }`，结果 `UiSetViewportPopoutResult { popped_out }`。校验菜单归属；该菜单还没有 viewport 槽位时报错“该菜单没有可弹出的画面”。重复请求幂等。
- 通知 **`event.viewportPopoutChanged`**（宿主→插件）：`EventViewportPopoutChangedParams { menu_id, popped_out }`。弹出 / 收回的**每一次**状态变化都发（无论由插件请求、用户关闭独立窗口、点“收回到页面”还是宿主自行关闭），插件按幂等处理。
- 通知 **`ui.viewportCursor`**（插件→宿主，只对 shared_memory 模式生效，hwnd 模式忽略）：`UiViewportCursorParams { menu_id, mode, visible, x, y, shape_id, shape? }`
  - `mode`：`"default"`（系统默认光标、无叠加）/ `"system"`（主控：把控件上的系统光标换成该形状；`visible=false` 时隐藏光标）/ `"overlay"`（只看：系统光标保持默认箭头，在 (x,y) 处叠加绘制形状；`visible=false` 时不绘制）。常量类 `ViewportCursorModes`。
  - `x`、`y`：相对共享内存**帧图像**的 0–1 坐标（插件把协议里“编码画面”坐标原样传入即可，因为帧就是解码后的编码画面）。
  - `shape_id`：0 = 本机默认箭头；≥1 时宿主按 id 缓存形状（每槽位最多 64 个，超出丢最旧的）。
  - `shape`（`ViewportCursorShape { width, height, hotspot_x, hotspot_y, png }`）：宿主没见过该 id 时插件必须附带（插件按“自本次 attachViewportSurface 以来已发送的 id”跟踪）。宽高 1–256、热点在范围内、png base64 ≤ 512 KB，否则整条通知忽略。
- `EventViewportInputParams.ClickCount`（`click_count`，int，缺省 0）：`mouse_down` 时填连击次数（Avalonia `PointerPressedEventArgs.ClickCount`）。
- `IHostUiBridge` 新增成员都要**带默认实现**（不破坏现有测试桥）：`Task<bool> SetViewportPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title)`（默认抛 `NotSupportedException`）、`void OnViewportCursor(string pluginId, UiViewportCursorParams p)`（默认空）。`PluginManager` 增加路由、校验与 `SendViewportPopoutChangedAsync(pluginId, menuId, poppedOut)`。

### 4.2 主程序行为（`ViewportHostController` 等）

- `CreateViewportElement` 改为返回槽位的**包装控件**（同一槽位始终返回同一个包装控件）。未弹出时包装控件承载真实画面元素（hwnd 占位控件或 `SharedMemoryViewportControl`）；弹出后包装控件改为显示占位卡片：文字“画面已在独立窗口中显示”与按钮“收回到页面”（点击即收回并通知插件）。这样页面不必重新渲染。
- 弹出：创建独立的顶层 Avalonia 窗口（不设 Owner，主窗口隐藏到托盘时它仍显示），标题为插件给的 title（缺省“画面”），图标 `TrayIconService.CreateAppIcon()`，黑色背景，初始大小按画面宽高比、约 1280×720 DIP 居中，最小 320×180，可最大化。把真实画面元素移入该窗口。
  - hwnd 模式：用 `SetParent` 把槽位的 STATIC 子窗口挂到独立窗口的 HWND 下，按新窗口中的位置用 `SetWindowPos` 定位；`UpdateSlot` 的定位、可见性与 `event.viewportChanged` 要按元素**所在的 TopLevel**（主窗口或独立窗口）计算，而不是写死主窗口。收回时挂回主窗口。
  - shared_memory 模式：把 `SharedMemoryViewportControl` 移入独立窗口；输入照常以 `event.viewportInput` 发送（同一 menu_id）。
- “同一时刻只有一个槽位可见”（`_activeKey`/`HideAllExcept`/`HideAll`）只约束**未弹出**的槽位；已弹出的槽位不受页面切换、`HideAll` 影响，离开插件页面后独立窗口继续显示。
- 用户关闭独立窗口 → 收回到页面（若页面已不显示该槽位，则只隐藏）并发 `event.viewportPopoutChanged(false)`。插件停止 / 退出、主程序退出、`Dispose` 时关闭该插件的全部独立窗口（不必再通知已退出的插件）。
- `SharedMemoryViewportControl`：
  - 实现 `ui.viewportCursor`：`system` 模式下指针在图像区域内时 `Cursor` 设为由形状生成的自定义光标（按 shape_id 缓存 `Cursor` 对象；`visible=false` 用 `StandardCursorType.None`），图像区外为箭头；`overlay` 模式在 `Render` 中画面之后叠加绘制形状（位置 = 图像矩形内的 (x,y) 减去按比例缩放后的热点）；`default` 模式恢复箭头、不叠加。
  - 形状缩放：按“图像显示宽度 / 帧宽度”的比例缩放（system 模式再乘以 RenderScaling 换算到物理像素生成光标位图），结果宽高限制在 16–128 物理像素内，保持宽高比。
  - `mouse_down` 填 `click_count`。
- 声明式渲染器只需适配包装控件（继续放在原 viewport 位置）；不改插件 Schema 语义。
- 文档：`插件开发规范.md` 的 viewport 章节补充 `features`、`ui.setViewportPopout`、`event.viewportPopoutChanged`、`ui.viewportCursor`、`click_count`。

## 5. 屏幕共享插件（`plugins/ScreenShare`）

### 5.1 编解码：只 H.265 + 只硬件

- 删除全部 H.264 编码 / 解码路径与协商（`codecs` 消息、`DesiredCodec`、`ConsumeCodecDirty`、H.264 包类型、`_h264HardwareFailed` 等）；可以保留只含 `Hevc` 的 `VideoCodec` 或直接去掉 codec 参数，由实现者取舍，但不得残留可走到 H.264 的代码。
- 编码：只用 H.265 **硬件**编码器。Windows：MF 硬件 HEVC MFT；Linux：VAAPI / NVENC / QSV 的 HEVC；macOS：`hevc_videotoolbox`（`-allow_sw 0`）。都不可用时共享失败，提示“本机没有可用的 H.265 硬件编码器，无法共享屏幕（仍可观看）。”（各平台可补充原因，如缺驱动、缺 ffmpeg）。
- 解码：只用硬件解码。Windows：D3D11 硬件解码（删除 MF 软解与 `WindowsSharedMemoryViewer`；Windows 主程序固定 hwnd 模式，若遇到 shared_memory 模式则提示不支持）。Linux / macOS：ffmpeg 硬解且**强制硬件帧**（`-hwaccel_output_format <硬件格式>` + 滤镜 `hwdownload,format=nv12` 再转 BGRA；软件回退的帧过不了 `hwdownload`，从而杜绝静默软解）。Linux 用 VAAPI / CUDA；macOS 用 `-hwaccel videotoolbox -hwaccel_output_format videotoolbox_vld`。
  - 已知局限（macOS）：`hwdownload` 只能拦住 ffmpeg 自己的软件回退。ffmpeg 为 H.265 创建 VideoToolbox 会话时设置的是 `EnableHardwareAcceleratedVideoDecoder`（启用）而不是 `RequireHardwareAcceleratedVideoDecoder`（要求），硬件只覆盖部分分辨率 / 档次时 VideoToolbox 可能在内部改用软件解码，输出的仍是 `videotoolbox_vld` 帧。前置判断只有 `VTIsHardwareDecodeSupported('hvc1')`（只看编码类型）与 320×240 样本试解码，无法排除这种情况；要严格只用硬件，需要自建设置了 Require… 的 `VTDecompressionSession`，当前实现没有这样做。
- 观看前检查：观看端在连接前确认本机支持 H.265 硬件解码，不支持时不连接，提示“本机不支持 H.265 硬件解码，无法观看。”。观看中硬解码器故障时重建（最多 3 次），仍失败则断开并提示“H.265 硬件解码失败，已断开。”。
- 界面文字：状态只显示“H.265 硬件编码”“H.265 硬解”，去掉“软件 / 软解 / H.264”。设置页的能力提示要分别说明“能否共享（硬件编码）”与“能否观看（硬件解码）”。

### 5.2 码率

- 选项 2 / 4 / 8 / 12 / 16 / 20 Mbps，默认 8。设置页删除“画质”码率项；`ShareSettings.BitrateMbps` 不再使用（读取旧配置时忽略）。
- 每次开始共享以 8 Mbps 起步；`set_bitrate` 改变后广播 `bitrate_state`，共享端状态行显示当前码率，如“共享中 · 1920x1080@30fps · 8 Mbps · 观众 2 人 · H.265 硬件编码”。
- 运行中改码率不得重启整个共享、不得断开观众：`IVideoStreamHost` 提供当前码率与“码率已变”标志，流媒体循环检测到后：Windows 先尝试 `ICodecAPI` 设置 `CODECAPI_AVEncCommonMeanBitRate`（及支持时的 `CODECAPI_AVEncCommonMaxBitRate`），失败则重建编码器；Unix 重启 ffmpeg 编码子进程（不计入编码器失败）。之后都强制关键帧。
- 观看端工具栏新增下拉 `bitrate`（标签“码率”），值随 `welcome.bitrate_mbps` 与 `bitrate_state` 更新；用户选择后发 `set_bitrate`（不乐观改值，等 `bitrate_state`）。

### 5.3 光标（使用主控端鼠标）

- 采集一律不含光标：WGC `IsCursorCaptureEnabled=false`（DXGI 路径本来不画）、x11grab `-draw_mouse 0`、avfoundation `-capture_cursor 0`。
- 新平台抽象（`Platform/` 下）：
  ```csharp
  public interface ICursorSource
  {
      /// 采样当前光标。坐标为相对采集源区域（显示器 / 窗口，与远控注入同一坐标系）的 0–1 值，可超出 0–1（表示在区域外）。
      /// 拿不到时返回 null。不得抛异常；会在专用后台线程上以最高 60 Hz 调用。
      CursorSample? Sample(VideoCaptureTarget target);
      /// 取形状位图（BGRA，非预乘 alpha）。shapeKey 来自 Sample；拿不到返回 null（服务端退回默认箭头）。
      CursorShapeImage? GetShape(long shapeKey);
  }
  public readonly record struct CursorSample(bool Visible, double SourceX, double SourceY, long ShapeKey); // ShapeKey 0 = 未知 / 默认箭头
  public sealed record CursorShapeImage(int Width, int Height, int HotspotX, int HotspotY, byte[] Bgra);
  ```
  `IScreenSharePlatform` 增加 `ICursorSource CursorSource`（提供 `NullCursorSource`）。
- 共享端：有观众时以 60 Hz 采样；区域外或 `Visible=false` 视为不可见；坐标按 letterbox 换算到编码画面（`MapViewerToSource` 的逆运算，抽成纯函数并测试）；`ShapeKey → shape_id` 由服务端分配（`ShapeKey=0` 或取形状失败 → `shape_id=0`），PNG 编码结果按 shape_id 缓存；每位观众记录已发送的 shape_id；只在状态变化时发 `cursor`。
- 平台实现：
  - Windows：`GetCursorInfo`（`CURSOR_SHOWING`、`hCursor`、屏幕物理坐标；插件进程须为 Per-Monitor V2 DPI 感知，确认 manifest / 启动设置）；形状用 `GetIconInfo` + `GetDIBits` 转 32 位 BGRA，处理带 alpha、无 alpha（用掩码生成 alpha）与单色光标（AND/XOR 掩码；反色像素近似为黑色带白边或直接黑色），以 `hCursor` 为 ShapeKey 缓存。
  - Linux：XFixes（`XFixesGetCursorImage`：位置、热点、`cursor_serial` 作 ShapeKey；像素为 `unsigned long` ARGB，64 位系统上每像素 8 字节需取低 32 位）；无 XFixes 或 Wayland 时返回 null。
  - macOS：位置用 `CGEventCreate(NULL)` + `CGEventGetLocation`（全局点坐标换算到采集显示器）；形状用 AppKit `NSCursor.currentSystemCursor`（objc 运行时，取 image 与 hotSpot 转位图），失败则 ShapeKey=0；`CGCursorIsVisible` 可用时用于可见性。
- 观看端：
  - 主控（正在远控）：画面区域内显示本机系统光标，形状 = 当前远端形状（`shape_id=0` 用默认箭头，`visible=false` 隐藏）。不叠加绘制。
  - 只看（未远控）：系统光标保持默认箭头，按 `cursor` 消息在画面上叠加绘制远端光标。
  - Windows（hwnd 模式）：`EmbeddedD3D11Renderer` 处理 `WM_SETCURSOR`（客户区画面内用 `CreateIconIndirect` 生成的 HCURSOR，按 shape_id 缓存并在释放时 `DestroyIcon`；画面外用箭头），叠加用 D3D11 alpha 混合画一个纹理四边形；光标更新即使没有新视频帧也要重绘。形状按画面缩放比例缩放，限制在 16–128 物理像素。
  - Linux / macOS（shared_memory 模式）：由 `SharedMemoryViewportPresenter` 发 `ui.viewportCursor`（主控 `system`、只看 `overlay`、未连接 `default`），节流 ≤ 60 次/秒，形状首次使用时附带。
- 观看端工具栏在远控按钮旁显示说明“使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。”。远控仍只有这一种方式，没有开关。

### 5.4 独立窗口

- 观看端工具栏新增按钮 `btn_popout`：未弹出时“独立窗口”，弹出后“收回到页面”；宿主不支持 `popout` 时隐藏。
- 未远控时双击画面（左键）切换弹出 / 收回；远控时双击照常发给远端。
  - Windows：渲染窗口类加 `CS_DBLCLKS`；未远控时 `WM_LBUTTONDBLCLK` 触发切换；远控时把 `WM_LBUTTONDBLCLK` 当作普通左键按下发送。
  - shared_memory：`event.viewportInput` 的 `mouse_down`、`button="left"`、`click_count==2` 且未远控时切换。
- 切换调用 `ui.setViewportPopout`，标题“屏幕共享 - {对方名称}”；以 `event.viewportPopoutChanged` 为准更新按钮文字。退出观看模式前若已弹出，先收回。

### 5.5 分辨率与显示

- 共享端分辨率预设与 `ResolveTargetSize` 不变；观看端没有分辨率选项，等比居中缩放显示（现状已满足，保持）。

### 5.6 其他

- `manifest.json`：version 2.0.0，min_host_version 2.0.0，platforms 不变。README 更新：H.265 硬件编解码要求（各平台显卡 / 驱动说明）、使用主控端鼠标、独立窗口、码率；顺带修正上一轮留下的说明问题（Linux 程序窗口按屏幕区域采集会采到覆盖窗口；macOS 只能共享整块屏幕、系统声音需虚拟声卡）。
- 测试：删除或改写依赖 H.264 / 软解 / 共享端码率设置 / 光标参数的测试（见代码地图第 8 节），新增：协议 v2（旧观众被拒、`set_bitrate` 广播、`cursor` 与 `cursor_shape` 只发一次）、letterbox 逆映射、光标位图转换纯函数、解码参数强制硬件帧、宿主弹出 / 收回与光标通知（无界面测试，shared_memory 模式）。`ScreenShareControlPolicyTests` 偶发端口冲突时改用可注入端口或在测试间可靠释放。

## 6. 实施顺序（一次只运行一个代理）

1. `host-v2`：第 4 节（Contracts、HostCore、App、测试、插件开发规范.md）。
2. `ss-core-v2`：第 3、5 节中平台无关部分与 `Platform/Unix/**` 共享设施（含 `SharedMemoryViewportPresenter`、`FfmpegVideoStreamer`、`FfmpegVideoViewer`、`FfmpegArgs`），定义 `ICursorSource` 等抽象。为保持可编译，可在 `Platform/Windows|Linux|MacOS` 里做**最小的机械改动**（如删去已不存在的成员引用），功能留给平台代理。
3. `ss-windows-v2`：`Platform/Windows/**` 的全部 Windows 功能（编码、硬解、光标源、渲染器光标与双击、码率实时调整）。
4. `ss-linux-v2`：`Platform/Linux/**`。
5. `ss-macos-v2`：`Platform/MacOS/**`。
