# Codex Account Switcher Plus

Windows x64 上的 Codex 桌面版账号与工作区管理工具。基于 [liuzhao1225 的 Codex Account Switcher](https://github.com/liuzhao1225/codex-account-switcher) 开发，由 Aerhuo 独立维护。与 OpenAI 无隶属关系。

[**下载最新版 Windows x64**](https://github.com/Aerhuo/CodexAccountSwitcher-Plus/releases/latest/download/Codex-Account-Switcher-windows-x64.exe) · [版本说明与 SHA-256](https://github.com/Aerhuo/CodexAccountSwitcher-Plus/releases/latest) · [MIT 许可](LICENSE) · [第三方声明](THIRD_PARTY_NOTICES.md)

## 开始使用

1. 安装 Codex Windows 桌面版。退出托盘里正在运行的旧版切号器，避免与原版同时写入登录信息。
2. 把下载的 EXE 放到自己有写入权限的固定文件夹，双击启动。程序内置 .NET 和 Swift，首次运行会解包到当前用户目录。
3. 打开「管理账号」登录，点击「同步工作区」。可以收藏常用工作区，隐藏暂时不用的条目，或为登录失效的条目重新登录。
4. **先保存工作再切换**。切号器会尝试关闭并重启 Codex，可能中断正在执行的任务。v1.4.1 增加了启动重试，检测到进程后窗口仍可能需要几秒才显示。

## 外部 API

在「API 管理」中手动填写 Responses 接口地址，填写对应密钥，设置默认模型和思考深度。启用前请确认服务商可信，发送的对话和项目内容可能由服务商处理并产生费用。[配置、余额查询与恢复说明](API.md)

## 自动续答

在首页选择一条本机对话，核对账号和工作区。检测到明确的额度中断后，切号器会在额度恢复时尝试续答一次。默认关闭，启用后可能消耗额度并修改项目。[使用说明与限制](AUTO_RESUME.md)

## 额度与预热

- 按工作区查看服务端返回的额度和重置时间。支持 5 小时、每周及 Free 单周期显示。数据有延迟，待刷新表示暂时没有可用的新数据。
- 可手动刷新、接收低额度提醒，也可单独、批量或定时预热。**预热会发送真实请求，可能消耗额度或产生费用**。额度窗口由服务端决定。多台设备建议只在一台上开启定时预热。
- 请只使用有权访问的账号，并遵守服务条款及工作区规定。账号和计划保存在本机。请把 auth.json 和账号目录视作密码，不要上传到 GitHub 或附在问题报告中。

## 更新与校验

程序默认在启动时及每 6 小时检查本仓库的签名更新清单，隐藏到托盘并空闲后自动更新。可在设置关闭。v1.6.4 的 EXE 没有 Windows 代码签名。可在下载目录运行以下命令，与对应版本的 SHA256SUMS.txt 比对。

~~~powershell
Get-FileHash .\Codex-Account-Switcher-windows-x64.exe -Algorithm SHA256
~~~

## 从源码构建

使用 Windows x64、Swift for Windows（建议 6.3.3，含所需的 Visual Studio C++ 工具和 Windows SDK）、.NET 10 SDK 和 PowerShell 7。在仓库根目录运行以下命令。

~~~powershell
./scripts/package-windows.ps1
~~~

脚本编译 Swift 后端，再打包 WPF 前端，在 windows/artifacts 中生成 EXE 和校验文件。若找不到运行库，请用 -SwiftRuntimeDirectory 指定包含 Foundation.dll 的 Swift x64 运行库目录。重新分发前请核对实际打包的 DLL 和对应许可。

本仓库包含 Windows 版本源码。v1.6.4 的源码见 [v1.6.4](https://github.com/Aerhuo/CodexAccountSwitcher-Plus/tree/v1.6.4)。公开构建使用本仓库的项目元数据，不提供私有签名密钥。自行发布分支时请关闭自动更新或更换 WindowsUpdater.cs 中的仓库、更新地址和验证公钥，避免新版本覆盖自己的改动。
