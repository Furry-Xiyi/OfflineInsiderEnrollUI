# Offline Insider Enroll UI

WinUI 3 工具，可查看本地 Windows Insider 状态，并在确认后申请管理员权限加入或退出。不需要 Microsoft 帐户；Windows Update 下载仍需联网。加入成功只表示应用了本地配置，不保证服务器推送。

- 项目基于 WinUI 3 模板，保留模板的 .NET 8、Windows App SDK 与 Community Toolkit 配置。
- 窗口使用官方 OverlappedPresenter 设置最小尺寸，并跟随显示缩放。
- 普通实验频道与 Beta 根据系统基线映射到常规或 26H1；未来平台为独立选项。旧 Canary 显示实际已有状态，不作为新选项。未来平台不能通过本工具降级。
- [Microsoft Flight Hub](https://learn.microsoft.com/windows-insider/flight-hub/) 提供正式通道与构建信息；离线配置参考 [OfflineInsiderEnroll 2.6.7](https://github.com/abbodi1406/offlineinsiderenroll/releases/tag/2.6.7)。后端保留 MIT 许可证，未携带硬件检查绕过或管理策略重置。
- 保留原应用包标识：[Microsoft Store](https://apps.microsoft.com/detail/9PD1QWVK1XPF)。

用 Visual Studio 打开 OfflineInsiderEnrollUI.slnx，选择 x64 或 ARM64。打包发布时根据项目签名环境提供证书。