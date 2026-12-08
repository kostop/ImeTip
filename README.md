# InputTip

> 独立项目，与 aardio/ImTip、abgox/InputTip 等项目无关联。

Windows 上的 macOS 风格中英文输入状态提示：在文本光标**右下角**显示一个深色圆角小方块，内容为 `中` 或 `英`。

## 效果

- 22×22 逻辑像素方形，5px 圆角，半透明深灰背景 + 柔和阴影，白色 13px 系统字体
- 120ms 淡入、150ms 淡出；输入时跟随光标移动，空闲 1.2s 后淡出

- 只在检测到真实文本插入符时出现，不会在按钮、列表等非输入区域弹出
- 托盘图标右键：开机启动 / 退出

## 检测链路

- 输入法状态：`ImmGetDefaultIMEWnd` + `WM_IME_CONTROL`（`IMC_GETOPENSTATUS` / `IMC_GETCONVERSIONMODE`）；对不上报状态的应用，用 Shift 短按推断一次切换
- 光标位置：`GetGUIThreadInfo` 系统插入符 → MSAA `OBJID_CARET`（Chromium/Electron）→ UI Automation `TextPattern`（含子树搜索）→ 窗口与元素边界校验
- 全部接口都不支持时，优先用 **IME 候选窗位置**反推插入符（候选窗由输入法贴光标绘制，微信/Qt、Windows Terminal 的 TUI 都适用），并缓存 10 秒
- 仍无锚点时（无候选窗、无 IME 上下文）退化为鼠标指针位置——与 ImTip 文档一致；只在输入状态切换时触发
- 渲染：WPF 矢量绘制到 `RenderTargetBitmap`（预乘 alpha），`UpdateLayeredWindow` 合成

## 直接运行（免构建）

下载 [ImeCaretIndicator.exe](https://github.com/kostop/InputTip/releases/latest/download/ImeCaretIndicator.exe) 双击即可，无需安装任何运行时。

首次启动会自动把自身路径写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 实现开机自启；托盘图标右键可关闭自启或退出。

## 构建

需要 Windows 自带的 .NET Framework 4.8 编译器（无需安装 SDK）：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

生成 `ImeCaretIndicator.exe`，双击运行即可；程序会把自身路径写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 实现开机启动。

## 已知限制

- 微信聊天框（Qt 自绘）无插入符接口，切换中英时在鼠标指针处显示（ImTip 同款兜底）；指针不在输入框附近时位置会偏
- 管理员权限窗口之上不会绘制（普通权限进程的限制）
- 非中文键盘布局统一显示 `英`

## 致谢

检测链路与表现参考了这些开源项目：

- [HaujetZhao/IME-Indicator](https://github.com/HaujetZhao/IME-Indicator)（MIT）：系统插入符 / UIA / 兼容性分层思路
- [Hinaser/is-ime-on](https://github.com/Hinaser/is-ime-on)（MIT）：badge 形态与「光标下方」定位
- [aardio/ImTip](https://github.com/aardio/ImTip)（MIT）：输入法状态提示的产品形态

## License

MIT
