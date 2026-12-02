# Windows 管理器结构

A5 的主界面使用 WPF + XAML；旧的 WinForms `MainForm` 已移除。原生壁纸服务继续使用同一 STA 线程中的 WinForms 下层窗口与 WPF 视频绘制，不改变官方客户端安装文件。

- `ManagerWindow.xaml`：主页面、导航、三栏与设置页布局、数据绑定。
- `ManagerStyles.xaml`：统一颜色、间距和控件模板。
- `ManagerTheme.cs`：管理器专用的动态明暗色板，覆盖自身窗口、菜单与对话框；不修改系统或官方客户端主题。
- `WpfManagerControls.cs`：响应式壁纸排列、原位编辑、聚焦滑块等展示控件。
- `ManagerWindow.xaml.cs`、`ManagerDialogs.cs`：输入交互、窗口与托盘生命周期、原生文件选择和辅助对话框。
- `ManagerViewModel.cs`：草稿、应用状态、分组与导入、偏好和布局持久化。它不创建或激活窗口，可使用替身服务做交互检查。
- `DreamSkinService.cs`：媒体准备、普通官方客户端识别、显式应用与取消、主题读写。
- `NativeWallpaperHost.cs`、`NativeWindowOpacity.cs`：图片/视频呈现、窗口跟随、透明度所有权、失败回退与异常退出恢复。
- `WallpaperPresentation.cs`、`WallpaperPresentationStorage.cs`：完整不可变参数快照与 schema 1 兼容读取。高级字段独立验证并为旧版本补默认；只在显式应用后原子保存。
- `WallpaperPreviewSurface.cs`、`WallpaperImageEffects.cs`：预览与实际壁纸共用图片/视频画布、目标像素几何、PS 2.0 色彩效果和播放器。可信着色器源仅在本进程编译一次，默认画面绕过效果；管理器预览使用独立音频许可保持无声。
- `AdvancedWallpaperPanel.xaml/.cs`：独立高级设置面板、数值校验和草稿复位。
- `OfficialWindowPreview.cs`：通过 DWM 缩略图在管理器内展示已验证的官方客户端区域；核对进程路径、启动时间与窗口身份，不读取聊天文字、不发送输入或落盘画面。源窗口透明度与缩略图透明度独立。
- `AutomaticPausePolicy.cs`：只读电源及同屏前台全屏状态。自动暂停冻结媒体并保留壁纸与透明度，手动暂停则恢复原窗口外观；两种状态分开记录。
- `Models.cs`、`WallpaperLibraryState.cs`：可迁移的库元数据及有界、原子保存。移除分组/引用不删除源媒体。
- `WallpaperFileRemoval.cs`：独立的 Wallpaper Engine 项目回收命令。确认时固定项目身份与子树指纹，执行前重新验证并锁定祖先目录；只接受 Shell 回收，不提供永久删除降级。完成回执用于恢复库记录整理，不会自动重试源目录删除。

控件编辑只改变草稿。点击应用后，服务使用该时刻的不可变参数快照；后续编辑属于下一次应用。暂停、移除、恢复原样会取消在途请求。切换设置页或分组不会覆盖草稿，也不会触发应用。

A7 的应用进度保留同一个控件，并在新请求开始时同步归零。阶段通知单调前进，收到媒体提交结果后才完整变绿定格；失败、取消与晚发播放错误分别改变终态，不能靠经过时间推断成功。大预览与小预览移动同一个播放器和进度控件，参数编辑不重开媒体。分组排序保存稳定 ID，内置分组改名只修改显示名称。

界面、服务及原生窗口操作都在 WPF Dispatcher 的 STA 线程上。文件扫描、图像解码和守护启动移至后台；返回的缩略图先冻结，再交给界面。库写入先保存独立副本，成功后更新内存状态。

`--self-test` 包含独立临时目录下的库/服务检查、WPF Dispatcher 异步交互检查和隐藏内容渲染检查。`--native-wallpaper-smoke` 使用 WPF 消息循环验证实际图片/视频与恢复链路，不发送输入或激活官方窗口。测试输出与用户记录分开。

`--recycle-project-smoke` 是独立的显式诊断入口，只接受此前不存在的 D 盘 `recycle-smoke-a6-{GUID}` 目录；创建少量测试内容并检查真实回收结果。普通自检始终注入模拟回收，不操作系统回收站或用户媒体。

`--official-preview-smoke` 使用本进程自建窗口验证源透明度、缩略图透明度、遮挡、缩放、最小化与有边框窗口的客户区对应，仅记录已核对窗口归属的颜色点和数值 JSON；不采集官方客户端画面。A7 自检另覆盖真实着色器离屏像素、高级参数事务与草稿隔离、整数节点、明暗/多 DPI 高级面板和展开预览布局。
