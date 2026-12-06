<p align="center"><img src="windows/assets/brand/codex-dream-skin.png" width="120" alt="codex dream skin 标志"></p>

# codex dream skin

**codex dream skin** 基于 CCDawn 的 Codex Dynamic Skin 二次开发，是为 Windows 11 上的 Codex 桌面端做的一款轻量皮肤软件，内置可选的会话统计与上下文窗口用量插件。把喜欢的图片或动态壁纸放进 Codex，给平时用 AI 写代码的过程添一点乐趣。[上游项目](https://github.com/CCDawn/Codex-Dynamic-Skin)

**V1.0.1 正式版** · [下载 Windows x64 安装包](https://github.com/PascalePaF/codex-dream-skin/releases/latest) · [English](README.en.md) · [版本记录](CUSTOM_CHANGELOG.md) · [问题反馈](https://github.com/PascalePaF/codex-dream-skin/issues)

## 壁纸、预览和调色

- **Wallpaper Engine 工坊导入**。订阅后由 Steam 下载素材。管理器检测已下载完成的壁纸并自动入库，为兼容场景生成原尺寸静态图和 4K 视频。同一张卡片可切换静态或动态，也可以手动导入工坊项目，或直接拖入本地图片和视频。
- **收藏、分组与循环播放**。右键点击「收藏壁纸」，再到「收藏」分组查找。支持单张循环，也能让一个分组按顺序、循环或随机播放。切换间隔可设为 30 秒到 7 天。
- **点开预览看实际效果**。点击右侧预览图可放大，查看壁纸与当前真实 Codex 窗口的合成效果。调整画面位置、尺寸和透出程度后，点击「应用」。
- **像 Camera Raw 一样调一点颜色**。在高级面板调整曝光、色温、对比度、高光、阴影和饱和度等参数。也可以先点「自动调色」，根据壁纸的亮度和色彩生成一组参数，再按自己的喜好微调。图片和视频都可实时预览。
- **轻量播放与资源监测**。在管理器里查看管理器及其直接启动进程的 CPU、GPU 和内存占用。动态视频会按显示尺寸选择播放副本并复用缓存，兼容视频可开启「低 GPU 动态壁纸播放」进一步降低解码开销。

## 会话统计与上下文窗口

打开左侧「Codex 状态栏」并启用会话指标。输入框旁会显示两个可点击的读数。

- **输出速度 `tok/s`**。查看会话的速度样本、平均值、峰值，以及可以估算的 API 参考费用。
- **输入缓存命中率**。点击百分比查看最近一次请求的缓存情况，以及上下文窗口已用和剩余多少。

可在设置页实时预览透明或不透明外观。会话记录在本机处理，费用以实际账单为准。状态栏功能改编自 codex-statusbar。[来源与致谢](third_party/codex-statusbar/README.md)

## 安装与使用

1. 下载 Windows x64 的 Setup，用同页的 `SHA256SUMS.txt` 核对安装包。安装包自带运行时，Windows 可能显示发布者未验证。[正式版下载](https://github.com/PascalePaF/codex-dream-skin/releases/latest)
2. 正常打开官方 Codex 桌面客户端，再启动 codex dream skin。导入一张图片、一个视频，或从 Wallpaper Engine 工坊选择已经下载的壁纸。
3. 点击预览图查看效果，调好后点击「应用」。需要关闭皮肤时，点击「恢复原样」。

首次生成兼容的场景壁纸需要本机安装并打开 Wallpaper Engine。默认从场景录制 10 秒、30 fps 的 4K 视频，时长可在设置中调整。短片循环时的衔接取决于录制内容。

壁纸透出设置作用于整个 Codex 窗口，文字和按钮也会随之变淡。调到 100% 时窗口隐藏，鼠标可以穿过，仍可在管理器中恢复。升级会保留壁纸、分组和设置。

## 开源与开发

这是独立的开源项目，代码采用 MIT 许可证。[许可证](LICENSE) · [项目来源与品牌说明](NOTICE.md) · [Windows 构建说明](docs/build-windows.md) · [贡献指南](.github/CONTRIBUTING.md)
