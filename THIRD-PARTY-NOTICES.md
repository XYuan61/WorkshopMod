# 第三方文件与许可（Third-Party Notices）

本仓库包含以下第三方二进制 / 依赖，它们**不属于**本项目自有代码，各自遵循原始许可：

## 1. Newtonsoft.Json 13.0.4

- 位置：`packages\Newtonsoft.Json.13.0.4\`（csproj 通过 `HintPath` 引用 `lib\net45\Newtonsoft.Json.dll`）
- 许可：MIT
- 许可全文随包提供：`packages\Newtonsoft.Json.13.0.4\LICENSE.md`
- 用途：设置与存档的 JSON 序列化

## 2. Bannerlord.ModuleLoader（BUTR）

- 位置：`LoaderLib\Bannerlord.ModuleLoader.Workshop.dll`
- 版本：`1.0.1.50`（文件版本信息）
- 作者 / 公司：BUTR
- 许可：MIT（NuGet 项目声明 `PackageLicenseExpression=MIT`）
- SHA-256：`829459AF5EE4E5D52B1EAA47CABE35CBC7B97BBEE3B5149F70E7B0F88C70BD5F`
- 用途：按玩家游戏版本自动加载对应的 `WorkshopMod.v*.dll`（`Packaging\SubModule.xml` 的 `LoaderFilter`）

## 3. 游戏本体 DLL

TaleWorlds 的游戏本体程序集**不随本仓库分发**。编译所需的参考 DLL 需由使用者从自己的正版游戏安装目录中提取，按 `README.md`「编译」一节的目录结构放置。

## 4. 说明

本项目自身的源码、面板 XML 与文档按 MIT 授权（见 `LICENSE`）；该许可**不覆盖**上述第三方文件。
