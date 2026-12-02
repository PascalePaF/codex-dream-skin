<p align="center"><img src="windows/assets/brand/codex-dream-skin.png" width="120" alt="codex dream skin 标志"></p>

# codex dream skin

为 Windows 上正常启动的官方 Codex 桌面窗口添加图片与视频壁纸。选择壁纸、调整预览，再点击「应用」；切换壁纸不需要重启官方客户端。

[English](README.en.md) · [下载安装包](https://github.com/PascalePaF/codex-dream-skin/releases) · [版本记录](CUSTOM_CHANGELOG.md) · [问题反馈](https://github.com/PascalePaF/codex-dream-skin/issues)

这是由 [CCDawn/Codex-Dynamic-Skin](https://github.com/CCDawn/Codex-Dynamic-Skin) 定制而来的 **Windows 独立壁纸管理器**，当前版本 **V1.0.0.A9**。本项目并非 OpenAI 官方产品，也不要求通过本软件启动 Codex。软件代码采用 MIT 许可证，来源及图标说明见 [NOTICE](NOTICE.md)。

## 功能

- 简约自绘标题栏、明暗主题、统一弹窗、安装和卸载界面；任务栏与托盘使用西装主题图标。
- 图片、视频与已下载的 Wallpaper Engine 项目统一管理；支持分组、拖动排序、重命名和搜索。
- 库内移除只更新对应卡片，其余缩略图、滚动位置和未受影响的预览保持。
- Wallpaper Engine 导入提供完整比例预览、多选与搜索；场景项目自动渲染原画布并保存本地 PNG，支持进度、取消及逐项失败说明。
- 后台监测 Wallpaper Engine 下载，文件稳定后逐项生成原尺寸静态图与 4K MP4；持久缓存避免重复处理，支持暂停、仅生成图片和 5/10/15/30 秒视频。
- 将本地媒体拖进壁纸库即可导入引用；Ctrl+F 快速搜索，Esc 退出编辑或大预览。
- 可拖动三栏布局、完整比例缩略图、五种适配方式。
- 壁纸透出 0–60%，支持整数吸附、直接输入、键盘和滚轮。
- 高级面板提供缩放、位置、亮度、对比度、饱和度、色相、Gamma、视频速度、静音，以及电池/其他应用全屏时自动暂停。
- 大预览包含当前官方窗口的真实界面；点击「应用」才提交参数，进度完成后保持绿色成功状态。
- 暂停、移除、恢复原样；管理器异常退出后由独立守护恢复窗口原有透明状态。
- 安装、升级和卸载保留媒体、分组与设置；普通库移除只删除引用，删除 Wallpaper Engine 源项目是单独的回收站操作。

## 安装与使用

从 [Releases](https://github.com/PascalePaF/codex-dream-skin/releases) 下载目标版本的 Windows x64 Setup，核对同页 SHA256SUMS.txt。运行安装器，选择程序位置。默认使用 D:\EnglishDownloadInstallPath 下的独立目录；升级优先保留已确认的原安装位置。

正常打开官方 Codex，打开 codex dream skin，选择壁纸，调整右侧预览和参数，点击「应用」。退出管理器会恢复窗口外观。

需要 Windows 10/11 x64 和可见的官方 Codex 主窗口。安装包自带运行时。尚未做商业代码签名，Windows 可能显示发布者未验证；请使用本仓库来源及校验信息。

## 当前边界与数据

整窗模式会让**文字和按钮一起变淡**，不是只替换聊天背景。当前一次绑定一个可见主窗口，置顶窗口需先取消置顶。大预览是只读画面，窗口最小化或关闭时显示连接提示。

Wallpaper Engine Scene 导入生成完整场景的**静态 PNG**，保留场景画布分辨率。软件运行时默认监测已下载项目，首次会处理存量；文件稳定后在后台串行生成静态图和 **10 秒、30 fps 的 4K MP4**。设置中可以关闭监测、只生成图片、修改视频时长或暂停队列。重复启动复用已完成结果，源内容或视频参数变化时重新生成。原有视频按完整源文件保存，不通过放大预览图伪造清晰度。

首次场景生成需要本机已安装的正版 Wallpaper Engine 和下载完整的场景素材，程序按需启动它并创建独立临时渲染窗口，完成或取消后关闭该窗口。它不切换桌面壁纸、不捕获桌面或聊天窗口。视频由该场景窗口实际录制，保持比例和真实播放速度；输出为 30 fps，实际动画流畅度取决于 Wallpaper Engine 的原播放帧率。4K 输出不能增加源素材本来没有的细节，固定时长也不保证无缝循环。视频不录制系统声音。成品可脱离 Wallpaper Engine 使用；右键场景可添加已生成的视频到库，仍需点击「应用」。Web、应用程序类项目暂不支持，缺失的工坊素材需要先由 Steam 下载完成。

场景生成使用 Windows 10 1903 及以上的窗口捕获接口；PNG 最大 64 MiB、单边最大 16384 像素、总像素不超过 5000 万，超过限制会说明原因，不自动降低分辨率。可移植主题 ZIP 仍保持原有 10 MiB 背景图限制。

应用不修改官方客户端安装文件，不注入 CSS，不读取或上传聊天内容。设置及兼容运行时仍在 %LOCALAPPDATA%\CodexDreamSkin，源媒体保持原位置；场景成品、视频、队列记录、已保存的场景主题及播放缓存位于程序旁的 native-wallpaper-cache。默认安装在 D 盘时，这些生成数据也保存在 D 盘。后台生成达到 10 GiB 缓存上限时暂停，不自动删除成品；4K 录制会占用显卡和磁盘。卸载和普通库移除保留这些用户数据。系统文件选择器仍使用 Windows 原生界面。

## 开发

[Windows 构建说明](docs/build-windows.md) · [贡献指南](.github/CONTRIBUTING.md) · [安全问题](SECURITY.md)

主界面为 .NET 8 / WPF，窗口合成与恢复由 Windows API 完成。仓库保留上游运行引擎和 macOS 源文件用于追溯与兼容；本定制版只发布 Windows 管理器。

版本按 V1.0.0.A1、A2…递增；大版本开发使用 B1、B2…，完成版使用 V1.0.1。上游 1.8.8 是兼容引擎版本，与根目录 VERSION 的产品版本分开维护。
