# ImeTip

> 独立项目，与 aardio/ImTip、abgox/InputTip 等项目无关联。

Windows 上的 macOS 风格中英文输入状态提示：在文本光标**右下角**显示一个深色圆角小方块，内容为 `中`、`英` 或 `大`（Caps Lock）。

## 效果

- 22×22 逻辑像素方形，5px 圆角，半透明深灰背景 + 柔和阴影，白色 13px 系统字体
- 80ms 淡入、150ms 淡出；输入时跟随光标移动，空闲 1.2s 后淡出
- 支持切换输入法（Shift / Ctrl+Space / Win+Space）、Caps Lock 以及首次点击输入框即时触发
- 仅在可编辑输入场景触发，自动屏蔽浏览器只读正文、按钮与菜单等非输入区域
- 托盘图标右键：开机启动 / 退出

## 通用检测链路

不针对特定应用硬编码类名或窗口比例，按统一分层策略从精确到兜底逐级取位：

1. **系统插入符（`GetGUIThreadInfo`）**：覆盖记事本、WinForms、RichEdit、Scintilla、经典控制台等；支持混合 DPI 多屏物理坐标换算、虚拟屏幕边界校验与选中文本时的位置保持
2. **MSAA 插入符（`OBJID_CARET`）**：覆盖 Chrome、Edge、VS Code、Electron 等应用；校验 `STATE_SYSTEM_INVISIBLE` 过滤失焦残留
3. **原生 UIA 3.0 COM（`CUIAutomation8`，250ms 事务超时）**：优先 `TextPattern2::GetCaretRange`，回退 `TextPattern::GetSelection` + 标准单字符扩格（`ExpandToEnclosingUnit(Character)` + `CompareEndpoints` 方向判定）与行尾向前回退 1 字符，并辅以可编辑空输入框定位与只读 `Document` 黑名单拦截——原生覆盖 **Windows Terminal（含 OMP 等 TUI）**、WinUI 3、Word、WPF、Listary 及开放无障碍树的应用
4. **实时候选窗跟踪（`EVENT_OBJECT_SHOW`）**：在打字过程中持续观察微信输入法、微软拼音、搜狗、小狼毫等输入法候选窗（自动过滤阴影/装饰窗），换算实时插入符位置并以窗口相对坐标持久化锚定
5. **通用 I 型文本指针点击锚定（`IDC_IBEAM`）**：对默认隐藏无障碍树的自绘应用（如微信 4.x、自定义 Qt/Skia 界面等），在鼠标呈文本 I 型指针点击输入框时记录窗口相对锚点（按上下半区自动贴顶/贴底，随窗口移动与缩放自适应）；后续移开鼠标再按 Shift / Caps Lock 仍贴在输入框，不会乱吸到鼠标指针
6. **指针最后兜底**：仅在完全未建立任何锚点的 IME 窗口内发生状态切换时生效

- **输入法状态**：`GetKeyboardLayout` 判断中文布局，优先对焦点子控件调用 `ImmGetDefaultIMEWnd` + `WM_IME_CONTROL`（保留 `IMC_GETOPENSTATUS` 检查规避微信 CUAS 假镜像，并过滤切换瞬间的非法脏位），对延迟上报状态的场景配合 Shift 短按防抖推断
- **渲染**：WPF 矢量绘制到 `RenderTargetBitmap`（预乘 alpha）并缓存同状态位图，`UpdateLayeredWindow` 零抢焦点合成

## 直接运行（免构建）

下载 [ImeCaretIndicator.exe](https://github.com/kostop/ImeTip/releases/latest/download/ImeCaretIndicator.exe) 双击即可，无需安装任何运行时。

首次启动会自动把自身路径写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 实现开机自启；托盘图标右键可关闭自启或退出。

## 构建

需要 Windows 自带的 .NET Framework 4.8 编译器（无需安装 SDK）：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

生成 `ImeCaretIndicator.exe`，双击运行即可。

## 已知限制

- 管理员权限窗口之上不会绘制（普通权限进程的 UIPI 限制）
- 默认关闭无障碍树的自绘应用（如微信 4.2）在不做进程注入的前提下，空输入框首次定位依赖 I 型指针点击锚点，输入中文后自动切换为实时候选窗精准跟随
- 非中文键盘布局统一显示 `英`（开启 Caps Lock 时显示 `大`）

## 致谢

检测链路与表现参考了这些开源项目：

- [HaujetZhao/IME-Indicator](https://github.com/HaujetZhao/IME-Indicator)（MIT）：系统插入符 / UIA 单字符扩格与只读文档门控 / 混合 DPI 换算思路
- [Hinaser/is-ime-on](https://github.com/Hinaser/is-ime-on)（MIT）：badge 形态与光标下方定位
- [aardio/ImTip](https://github.com/aardio/ImTip)（MIT）：输入法状态提示的产品形态

## License

MIT
