# PCL 下载功能补丁工具
让新版本 PCL（Plain Craft Launcher 2）解除下载功能限制。

> 该工具是第三方项目，不代表 PCL 官方。`versions/` 中的归档文件保持官方原样。修改后的 exe 由用户自行生成，不应作为官方原版归档。

## 界面

把官方 PCL `.exe` 拖到窗口，或点击中央卡片选择文件，即可自动识别版本；页面显示识别出的版本，结束后显示成功、失败或「该版本无下载限制」。已应用过补丁的文件再次拖入会显示「该文件已应用补丁」，不会重复修改。

## 命令行模式

```text
PCL Download Patch.exe <输入exe> [输出exe]
```

- 仅给输入文件：与拖入窗口效果相同，补丁成功后直接替换原文件。
- 同时给输出路径：只生成补丁副本，不修改原文件（自动化验证用）。
- 首行输出工具版本（`PCL Download Patch v<版本号>`）。
- 退出码：`0` 补丁成功；`1` 无需处理（版本低于 2.99.0.0 或已打过补丁）；`2` 处理失败（错误信息输出到 stderr）。

## 版本策略

入口在 `PatchEngine.cs` 的 `ApplyVersionStrategy`，各版本策略集中登记在 `VersionStrategies` 数组（门槛版本 → 策略方法）：低于最早门槛版本（2.99.0.0）不调用补丁；匹配时取门槛不高于源版本的最新一条策略。PCL 发布新版本后，应编写专用策略方法并在登记表追加一行、先验证再发布（见仓库 `AGENTS.md` 的补丁版本策略约束）；专用策略就绪之前，未适配版本自动沿用最近的旧基线策略，若新版本 IL 结构已改变会因模式匹配失败而中止，不会替换源文件。

当前登记的基线策略：

| 门槛版本 | 策略方法 | 适用版本与思路 |
| --- | --- | --- |
| 2.99.0.0 | `PatchRestrictedBuild299` | 2.99.0.0 / 2.99.0.1：受限功能在编译期即被删除，需要重建被删的 IL（真实加载器、卡片可见性、整合包分发与对话框、安装按钮）。 |
| 2.99.1.0 | `PatchRestrictedBuild2991` | 2.99.1.0 / 2.99.1.1：受限功能完整保留在 IL 中，仅被 `ModSecret::HasDeveloperKey` 运行时守卫拦截；把五个守卫调用替换为 `ldc.i4.1`（恒真）即恢复官方完整实现。 |

## 构建

需要 Windows、Visual Studio 2022（.NET 桌面开发工作负载）和 .NET Framework 4.8 Developer Pack。

1. 在 Visual Studio 中打开 `PclDownloadPatch.csproj`。
2. 还原并构建 `Release`。
3. 产物位于 `bin\Release\net48\PCL Download Patch.exe`，Mono.Cecil 依赖嵌入在 exe 中。

命令行构建：

```powershell
dotnet build .\PclDownloadPatch.csproj -c Release
```

## 版本与发布

- 工具版本号在 `PclDownloadPatch.csproj` 的 `<Version>` 定义，GUI 底部与 CLI 首行都会显示。
- 改完源码直接推送即可，CI（`build-patch-tool.yml`）只做构建验证，**构建产物不进入仓库**。
- 发布新版本：只需更新 `<Version>` 并推送。`tag-patch-tool.yml` 检测到 `PclDownloadPatch.csproj` 变更后读取版本号，`v<版本号>` 标签不存在时自动打 tag 并派发发布流程；`release-patch-tool.yml` 随之构建并打包为 `PCL-Download-Patch.zip`（内含 `PCL Download Patch.exe`）发布到 [GitHub Releases](https://github.com/tooplick/pcl2/releases)。手动推送标签（个人凭据）也可直接触发。

本工具源码以 MIT 许可发布，声明见 [LICENSE](LICENSE)；Mono.Cecil 0.10.4 同样采用 MIT 许可，版权和许可文本见 `MONO-CECIL-LICENSE.txt`。

发布前须分别测试低于 2.99.0.0 的原版文件（应只显示“该版本无下载限制”）和受限版文件（应验证补丁结果及直接替换行为）。不要把补丁版 exe 加入 `versions/`。
