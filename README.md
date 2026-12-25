# ImeTip

> 独立项目，与 aardio/ImTip、abgox/InputTip 等项目无关联。

Windows 上的 macOS 风格中英文输入状态提示：在文本光标**右下角**显示一个深色圆角小方块，内容为 `中`、`英` 或 `大`（Caps Lock）。

## 效果

- 深灰圆角方块和白字按**光标所在屏幕的物理像素密度**自动调整，目标边长约 6.35 毫米。为兼顾 Windows 缩放，尺寸在 22 逻辑像素的 80%～125% 范围内校正，再跟随「文本大小」放大。最小边长 20 物理像素
- 远程桌面会话或屏幕未提供可靠密度时，改按 Windows 缩放计算。两台电脑通过键鼠共享分别使用实体屏幕时，各自按本机屏幕适配
- 拖动窗口跨屏或更改显示设置时自动适配，无需重启。靠近屏幕边缘时改放在光标左侧或上方，避开任务栏
- 单按 Shift 切换时直接显示，普通焦点提示用 80ms 淡入；输入时跟随光标移动，空闲 1.2s 后用 150ms 淡出
- 支持切换输入法（Shift / Ctrl+Space / Win+Space）、Caps Lock 以及首次点击输入框即时触发
- 仅在可编辑输入场景触发，自动屏蔽浏览器只读正文、按钮与菜单等非输入区域
- 托盘图标右键：开机启动 / 退出

## 通用检测链路

不针对特定应用硬编码类名或窗口比例，按统一分层策略从精确到兜底逐级取位：

1. **系统插入符（`GetGUIThreadInfo`）**：覆盖记事本、WinForms、RichEdit、Scintilla、经典控制台以及 Qt 5 `QWindowsInputContext` 在鼠标松开后创建的 2×2 隐形插入符；支持混合 DPI 多屏物理坐标换算、虚拟屏幕边界校验与选中文本时的位置保持
2. **MSAA 插入符（`OBJID_CARET`）**：覆盖 Chrome、Edge、VS Code、Electron 与小尺寸位图插入符；校验 `STATE_SYSTEM_INVISIBLE` 过滤失焦残留
3. **原生 UIA 3.0 COM（`CUIAutomation8`，120ms 事务超时，独立 MTA 后台线程）**：优先 `TextPattern2::GetCaretRange`，回退 `TextPattern::GetSelection` + 标准单字符扩格（`ExpandToEnclosingUnit(Character)` + `CompareEndpoints` 方向判定）与行尾向前回退 1 字符，并辅以可编辑空输入框定位与只读 `Document` 黑名单拦截——原生覆盖 **Windows Terminal（含 OMP 等 TUI）**、WinUI 3、Word、WPF、Listary 及开放无障碍树的应用
4. **真实光标 / 实时候选窗窗口锚定（`EVENT_OBJECT_SHOW` 事件驱动，无定时全量枚举）**：观察真实插入符与微信输入法、微软拼音、搜狗、小狼毫等输入法候选窗（自动过滤阴影/装饰窗），按窗口相对坐标持久化锚定（按上下半区自动贴顶/贴底、按回车回到行首），**绝不用鼠标点击坐标伪造光标位置**
5. **指针最后兜底**：仅在完全未观测到任何真实光标或候选窗的 IME 窗口内切换状态时生效

- **轻量架构**：实体键盘通过 Windows Raw Input 异步接收，低级键盘钩子兼容模拟输入和注册失败的情况。窗口变化由 `SetWinEventHook` 通知；不安装低级鼠标钩子，也不常驻轮询。切换输入状态时若暂时取不到光标，会在同一输入控件补查一次。
- **输入法状态**：单按 Shift 后，连续两次读到一致的新状态就显示，不再固定等待。仍读到原状态时会短暂复查；确认未切换也会提示当前状态。连续按时以最后一次为准，短暂的旧读数不会立即改回标识。ImeTip 只读取状态，不猜测或代替你切换输入法。
- **渲染**：使用 WPF（DirectWrite）在目标 DPI 下直接绘制，文字与阴影分层，按状态、DPI 和实际尺寸缓存位图。淡入淡出复用位图，不抢输入焦点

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
- 默认关闭无障碍树的自绘应用（如微信 4.2）在不做进程注入的前提下，优先读取其鼠标松开后创建的系统插入符；若应用未创建插入符，则在首次输入后锁定真实候选窗锚点，不跟随鼠标点击位置乱跳
- 非中文键盘布局统一显示 `英`（开启 Caps Lock 时显示 `大`）

## 致谢

检测链路与表现参考了这些开源项目：

- [HaujetZhao/IME-Indicator](https://github.com/HaujetZhao/IME-Indicator)（MIT）：系统插入符 / UIA 单字符扩格与只读文档门控 / 混合 DPI 换算思路
- [Hinaser/is-ime-on](https://github.com/Hinaser/is-ime-on)（MIT）：badge 形态与光标下方定位
- [aardio/ImTip](https://github.com/aardio/ImTip)（MIT）：输入法状态提示的产品形态

## License

MIT
