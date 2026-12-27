# WorkshopMod · 工坊扩展（Bannerlord Mod）

给《骑马与砍杀2：霸主》的工坊与商队扩展：工坊 5 级升级、缺料自动补货与仓库扩容，每间工坊还能配 1 支 AI 工坊商队。

## 这是什么

- **工坊 5 级升级**：在「家族 → 财务 → 工坊」面板直接花第纳尔升级自家工坊；Lv.2～5 花费 5,000 / 15,000 / 40,000 / 100,000（累计 160,000），满级产量 ×1.75、收益 ×2.40。
- **仓库不卡脖子**：缺料时自动从城镇市场补料（混合取料，默认开）；仓库容量随工坊等级扩大（同城自家工坊 6000 × 等级累加）；修复仓库原料重复超扣；工坊数量上限可设为 999（默认关）。
- **工坊商队**：每间工坊可配 1 支 AI 商队（Lv.1 / Lv.2 / Lv.3 = 50 / 75 / 100 人，无英雄队长）；每日自动补满编制，被毁后次日免费重建，工坊失去时立即清除。
- **12 种自定义工坊护卫**：步战 / 弩手 / 骑手 / 骑射 × T3 / T4 / T5，可在「雇佣兵」双栏配置面板里与原版雇佣兵按权重混编。
- **原料储备与自动补给**：工坊面板可调「原料储备比例」（0%–50%，默认 25%，每 5% 一档）；商队自动去其它城镇买回本工坊所需原料并入库，最高备半仓。
- **商队跑商**：工坊产出的贸易品改道进仓库，商队回城装货运到高价城镇卖出（单件仍受原版 1000 金币上限约束）。

## 兼容的游戏版本

`v1.3.15` / `v1.4.5` / `v1.4.6` / `v1.4.7` / `v1.4.8` / `v1.5.7`

同一份源码编译出**六个** dll，放在 `bin\Win64_Shipping_Client\`，由 `Bannerlord.ModuleLoader.Workshop.dll` 按你的游戏版本自动加载 —— **不要手动删其中任何一个**，删了会导致加载失败。

`Packaging\SubModule.xml` 挂载的是加载器；`Packaging\SubModule.单dll直挂.xml` 是只挂 `v1.4.8` 的备用形态（排障用，用法见文件内注释）。

更详细的玩法与数值说明见 [`Packaging\游玩攻略.md`](Packaging/游玩攻略.md)。

## 前置 Mod

`Bannerlord.Harmony` · `Bannerlord.ButterLib` · `Bannerlord.UIExtenderEx` · `Bannerlord.MBOptionScreen`（MCM）

`SubModule.xml` 同时声明了对游戏原生模块 `Native` / `SandBoxCore` / `Sandbox` / `StoryMode` 的依赖。

## 安装

1. 把 `WorkshopMod` 文件夹放进 `Mount & Blade II Bannerlord\Modules\`。
2. 确认目录结构为 `Modules\WorkshopMod\SubModule.xml` + `bin\` + `GUI\` + `ModuleData\`（不要套两层文件夹）；更新时四样要一起复制 —— 只覆盖 dll 漏掉 `GUI\` 会导致升级按钮 / 商队图标不显示，漏掉 `ModuleData\` 会导致工坊护卫自定义兵种不加载。
3. 在启动器里确认上面四个前置都已启用。
4. 更新后**完全退出游戏再启动**（读档 / 重开面板不算）。

## 编译

| 项 | 要求 |
|---|---|
| 语言 / 框架 | C# 7.3 / .NET Framework 4.8 |
| 参考 DLL | 仓库不含游戏 DLL；需自建 `..\..\版本参考DLL\v1.3`、`v1.4`、`v1.5` 三个目录 |
| 工程 | `Projects\WorkshopMod_v1.3.15 / v1.4.5 / v1.4.6 / v1.4.7 / v1.4.8 / v1.5.7.csproj`（`WorkshopMod.sln` 含全部六套） |
| 产物 | `BuildOutput\ReleasePack\bin\Win64_Shipping_Client\WorkshopMod.v<版本>.dll` |

三个容易踩的点：

1. **参考目录名不带小版本**：v1.3.15 用 `版本参考DLL\v1.3`，v1.4.x 用 `v1.4`，**v1.5.7 用 `v1.5`**。
2. `RefDllDir` 写的是 `..\..\版本参考DLL\...`，MSBuild 按 csproj 所在目录 `Projects\` 解析 ⇒ 落在**仓库根的上一级**目录（与仓库同级）。
3. 「自备游戏安装」不等于能直接编：游戏 DLL 分散在 `bin\Win64_Shipping_Client`、`Modules\Native`、`Modules\SandBox` 等处，要按各 csproj 的 `<HintPath>` 补进上面三个参考目录。

命令示例：

```powershell
foreach ($v in 'v1.3.15','v1.4.5','v1.4.6','v1.4.7','v1.4.8','v1.5.7') {
  MSBuild "Projects\WorkshopMod_$v.csproj" /t:Rebuild /p:Configuration=Release /p:Platform=x64
}
```

> 编译依赖随仓库提供：`packages\Newtonsoft.Json.13.0.4\` 与 `LoaderLib\Bannerlord.ModuleLoader.Workshop.dll`。

## 反馈问题

请用仓库的 **Issue** 模板（先搜一下有没有重复），务必带上：

- Mod 版本（启动器里显示的版本号）
- 日志：`Modules\WorkshopMod\logs\WorkshopMod.log`，以及 `C:\ProgramData\Mount and Blade II Bannerlord\logs\rgl_log_*.txt`；若崩溃另附 `Modules\WorkshopMod\logs\WorkshopMod_crash.log` 与 `native_crash.log`
- 复现步骤：做了什么 → 看到什么 → 期望什么
- 你的 Mod 列表（尤其是同样改工坊 / 商队 / 经济 / 仓库的 Mod）

## 想参与开发

读 [`CONTRIBUTING.md`](CONTRIBUTING.md)。共创先选路——**子 Mod（以 WorkshopMod 为前置、与官方共存）**还是**衍生版（修改本体、与官方不共存）**；版本号写法、GitHub 仓库做法、Fork/PR 说明见 [`CO-CREATION.md`](CO-CREATION.md)。

## 仓库里的二进制文件

`packages\Newtonsoft.Json*\`（csproj 用 HintPath 引用）与 `LoaderLib\Bannerlord.ModuleLoader.Workshop.dll`（按游戏版本加载对应 dll 的 loader）是**编译 / 运行必需**，刻意留在仓库里以保证「clone 下来就能编、装上就能跑」。

它们不是本项目的原创代码，各自遵循原始许可（清单与版本见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)）；游戏本体 DLL 与反编译源码**不在本仓库**。

## 许可

**MIT License** —— 允许使用、修改、分发、再分发与商用（保留署名、版权声明与许可文件）。

完整条款见 [`LICENSE`](LICENSE)，大白话说明见 [`LICENSE-FAQ.md`](LICENSE-FAQ.md)。

**署名与致谢**：二次发布 / 整合时请在 mod 简介与展示场合加一节「致谢」，注明原作者「巴旦尼亚费奥纳总冠军（xyuan61）」与原项目链接（社区约定，非 MIT 法律条件）；详见 [`NOTICE.md`](NOTICE.md)。


## 链接

- 官网：https://xyuan61.top/workshop.html
- B 站：https://space.bilibili.com/3493265775003723
- 爱发电：https://ifdian.net/a/XYuan61
- QQ 群：https://qm.qq.com/q/MXOFWuPisI

## 元信息

| 项 | 内容 |
|---|---|
| 作者 | 巴旦尼亚费奥纳总冠军（xyuan61）、小轩、小烬、小辕、小汐 |
| 当前版本 | v1.1.1 |
| 许可 | MIT |
