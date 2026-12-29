# 许可与第三方声明

## 上游项目

[Codex Account Switcher](https://github.com/liuzhao1225/codex-account-switcher/tree/129fc96f546a2d85af5e940a6bef1b68616e365e) · Copyright (c) 2026 liuzhao1225 · [完整 MIT 许可](LICENSE)

本项目沿用上游 Windows 界面与图标、Swift 后端、平台桥接及打包脚本。Aerhuo 的 Plus 版修改了账号与工作区管理、额度提醒、重新登录、预热、进程重启与更新机制。公开源码包仅保留 Windows 构建目标，调整了 Swift 包清单及项目元数据。项目代码按 MIT 许可发布。分发副本或实质性部分时请保留原版权声明和许可全文。

## Windows 发行包

第三方组件适用各自条款。项目 LICENSE 作为资源嵌入程序，运行库声明随运行库解包。详见 [组件来源与版本](windows/licenses/README.md)。

- [Swift](windows/licenses/Swift-LICENSE.txt)、[Foundation](windows/licenses/Foundation-LICENSE.txt)、[Dispatch](windows/licenses/Dispatch-LICENSE.txt)
- [ICU](windows/licenses/ICU-LICENSE.txt)、[Unicode](windows/licenses/Unicode-LICENSE.txt)
- [.NET](windows/licenses/DotNet-LICENSE.txt)、[.NET 第三方声明](windows/licenses/DotNet-THIRD-PARTY-NOTICES.txt)、[WPF](windows/licenses/WPF-LICENSE.txt)
- Swift 运行库目录中的 Microsoft Visual C++ 运行库（concrt140、msvcp140、vcruntime140 系列 DLL）受 Microsoft 单独许可。项目 MIT 许可不授予这些 DLL 的再分发权。请参阅 [Microsoft 再分发说明](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files?view=msvc-170) 和适用许可协议。

源码包不包含预编译的运行库。更换工具链或打包内容时，请同步核对许可文件。
