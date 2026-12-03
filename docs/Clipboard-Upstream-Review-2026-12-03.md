# 剪贴板历史复制与自动填入复核

核查日期为 2026-12-03。范围是单击历史条目、按 Enter 或显式粘贴后，写入系统剪贴板、恢复打开面板前的输入位置、发送 Ctrl+V。比较要求包括保留 Unicode、HTML、RTF、图片和文件引用，在 Windows 剪贴板被占用时保持界面响应，并在写入或焦点核对失败后保留可理解的反馈。当前应用为 .NET 8/WPF，按 MIT 分发。

## 上游源码对照

| 项目 | 已核实实现 | 对 DeskHub 的结论 |
| --- | --- | --- |
| Maccy | 选择历史后关闭非激活面板，写 `NSPasteboard`，按偏好或修饰键发送 macOS 键盘事件。自身标记防止重复采集，代码未在发送前核对指定窗口。 | MIT。可参考非激活面板及防回录，平台机制依赖 AppKit 和 Core Graphics。[选择条目](https://github.com/p0deje/Maccy/blob/e24f9977a30536093956a0e088178bb572dc1286/Maccy/Observables/History.swift#L349-L374) · [面板](https://github.com/p0deje/Maccy/blob/e24f9977a30536093956a0e088178bb572dc1286/Maccy/FloatingPanel.swift#L85-L94) · [许可证](https://github.com/p0deje/Maccy/blob/e24f9977a30536093956a0e088178bb572dc1286/LICENSE) |
| Clipy | 保存和发布多种 macOS 粘贴板数据。按偏好和辅助功能权限决定是否发送按键，监听读取后校验变更序号。 | MIT。可参考序号检查与手动降级，无 Windows 写入和焦点组件。官方近期已发布 1.4.2。[粘贴](https://github.com/Clipy/Clipy/blob/6ae0e1ec194760bca166925bbf2933a8242c847e/Clipy/Sources/Services/PasteService.swift#L69-L158) · [读取校验](https://github.com/Clipy/Clipy/blob/6ae0e1ec194760bca166925bbf2933a8242c847e/Clipy/Sources/Services/ClipService.swift#L137-L172) · [许可证](https://github.com/Clipy/Clipy/blob/6ae0e1ec194760bca166925bbf2933a8242c847e/LICENSE) · [发布](https://github.com/Clipy/Clipy/releases/tag/1.4.2) |
| EcoPaste 1.1.0 | 写入后等待历史计数更新，隐藏面板后等待 50 ms，再通过一个 `SendInput` 批次派发 Ctrl+V。Windows 写入依赖 `clipboard-rs 0.3.5`，其中多格式 `set` 会忽略部分打开及单格式写入错误，随后返回成功。 | Apache-2.0 产品，MIT 写入库。曾用单测核对单批按键序列，跨进程接收证据不足，交付继续使用现有按键时序。固定睡眠、未复核目标，以及部分写失败仍返回成功，均不符合本应用的自动回填条件。[粘贴入口](https://github.com/EcoPasteHub/EcoPaste/blob/175126926ea89a2165cc85def0309cd5d27e744d/src-tauri/src/commands/clipboard.rs#L394-L455) · [按键](https://github.com/EcoPasteHub/EcoPaste/blob/175126926ea89a2165cc85def0309cd5d27e744d/src-tauri/src/keystroke/windows.rs#L12-L77) · [写入库](https://github.com/ChurchTao/clipboard-rs/blob/85797aafaa40cc119451516fbab0a4fa67b3c6d3/src/platform/win.rs#L411-L460) · [许可证](https://github.com/EcoPasteHub/EcoPaste/blob/175126926ea89a2165cc85def0309cd5d27e744d/LICENSE) |
| Ditto | 先准备多种剪贴板格式和防回录标记，再发布并发送按键，粘贴统计交后台处理。前台恢复会暂改系统前台锁定参数，发送路径忽略等待返回值。外部入口只接受 Ditto 自己的历史 ID。 | GPLv3。其发布和后台统计的边界已与现有实现一致。当前分发及输入目标契约不支持直接接入其源码或 CLI。[发布](https://github.com/sabrogden/Ditto/blob/a80fd3536bc407cac8cce43b5682022282ace983/src/ProcessPaste.cpp#L25-L90) · [焦点处理](https://github.com/sabrogden/Ditto/blob/a80fd3536bc407cac8cce43b5682022282ace983/src/ExternalWindowTracker.cpp#L187-L301) · [外部入口](https://github.com/sabrogden/Ditto/blob/a80fd3536bc407cac8cce43b5682022282ace983/src/CP_Main.cpp#L334-L353) · [许可证](https://github.com/sabrogden/Ditto/blob/a80fd3536bc407cac8cce43b5682022282ace983/LICENSE) |
| CopyQ | 监视端使用独立进程和 Windows 剪贴板序号。写入提供者用操作来源标记确认结果。Windows 脚本粘贴执行时获取当前窗口，可配置 Ctrl+V 或 Shift+Insert，发送代码只拒绝零条按键事件入队。 | GPLv3。采用操作标记和序号核对的做法，原生读回复用 DeskHub 已有的局域网格式校验代码。CopyQ 的脚本接口无法传入 DeskHub 保存的原输入位置。[来源标记](https://github.com/hluk/CopyQ/blob/4027a8446cccf773e6e7e631a692397d8bc0bc8d/src/gui/clipboardspy.cpp#L49-L68) · [序号](https://github.com/hluk/CopyQ/blob/4027a8446cccf773e6e7e631a692397d8bc0bc8d/src/platform/win/winplatformclipboard.cpp#L17-L58) · [发送](https://github.com/hluk/CopyQ/blob/4027a8446cccf773e6e7e631a692397d8bc0bc8d/src/platform/win/winplatformwindow.cpp#L121-L142) · [许可证](https://github.com/hluk/CopyQ/blob/4027a8446cccf773e6e7e631a692397d8bc0bc8d/LICENSE) |

另核对了可嵌入的三个 .NET 库。`TextCopy` 只处理字符串。`Clowd.Clipboard 1.1.4` 吞掉 `SetClipboardData` 的写入错误。`Dapplo.Windows.Clipboard 2.0.89` 可用于 .NET 8，但仍需自行处理目标窗口和操作身份，当前 3.31.8 的包没有 .NET 8 编译目标。目前没有从这些候选中找到能同时保留本应用富格式、明确写入成功和原输入回填约束的可直接接入组件。[TextCopy](https://github.com/CopyText/TextCopy/blob/bfa27a60a999cde04d0dac8f7dc3ec7ff5de7ac1/src/TextCopy/IClipboard.cs#L3-L27) · [Clowd 1.1.4](https://github.com/clowd/Clowd.Clipboard/blob/2ccf29267d5dcbba9ce219542e84709033edb5b3/src/Clowd.Clipboard/ClipboardHandle.cs#L343-L365) · [Dapplo 2.0.89](https://api.nuget.org/v3-flatcontainer/dapplo.windows.clipboard/2.0.89/dapplo.windows.clipboard.nuspec) · [Dapplo 3.31.8](https://api.nuget.org/v3-flatcontainer/dapplo.windows.clipboard/3.31.8/dapplo.windows.clipboard.nuspec)

## 对抗性发现与处置

| 场景 | 处置 |
| --- | --- |
| 复制 A 后等待焦点，其他应用先写入 B。只判断剪贴板是否含通用防回录格式会误认带同名标记的 B。 | 每次需要自动或显式回填的写入都附唯一标记，后台在同一次原生读取锁内核对标记字节并取得序号，发送前再核对序号。读取被占用只重读，标记不匹配、序号变化或无法确认均取消快捷键发送。关闭自动填入所走的普通复制路径不用额外读回。[Win32 序号](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getclipboardsequencenumber) · [WPF 8 自定义流格式](https://github.com/dotnet/wpf/blob/v8.0.0/src/Microsoft.DotNet.Wpf/src/PresentationCore/System/Windows/dataobject.cs) |
| 原目标最小化且暂不处理窗口消息。 | 异步请求恢复窗口，继续等待实际前台及焦点。输入队列附加失败时拒绝继续设置跨线程焦点。[ShowWindowAsync](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-showwindowasync) · [AttachThreadInput](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-attachthreadinput) |
| 两次系统调用分别按下和松开，使用户输入可能在约 40 ms 的按住窗口内混入。 | 单次 `SendInput` 能保持事件连续，但完整接收只代表已入队。WinForms 接收实验中两种键序列均未收到预期事件，未形成可比较的实机结论。交付继续使用现有按下与松开逻辑。[SendInput](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput) |

序号的末次核对和目标实际消费剪贴板之间仍有跨进程时序间隔。管理员权限编辑器可能拒绝普通进程的合成输入。有些游戏或远程控制客户按帧或轮询键状态，可能漏掉同一批完成的按下和松开。复制期间用户若切到第三个应用且面板仍保持打开，当前逻辑仍可能尝试恢复打开面板前的应用。真实输入分发及第三方应用兼容性需要另外验收。

采用的范围为 Windows 异步恢复和操作身份核对，复用现有原生读取。纯文本、富文本、图片、文件及防回录能力继续沿用后台 Win32／STA 发布。

## 验证结果

- 相关单元测试 73 项通过。覆盖焦点等待、读回占用重试、键序列、历史及局域网原生发布的相关契约。
- 剪贴板交互 WPF 专项通过。覆盖富文本后台慢写、原格式与本次标记、设置保存及回滚、点击和 Enter、关闭开关后仅复制、手动粘贴。
- 独立 WinForms 进程的前台专项通过。在实际最小化窗口恢复后才调用发送替身，模拟剪贴板变化后不调用发送。该次测试未写入系统剪贴板，未向编辑器注入按键。真实剪贴板格式发布与第三方编辑器的端到端验收仍待完成。
- 另一次快捷工具综合回归在局域网收件取消目录选择框用例失败。该套件的设置页跳转及渲染子项先于该失败完成。
