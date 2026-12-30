# AgentMonitor

Windows 桌面工具，用于观察 Agent 在 **C 盘实际存储卷**上的文件活动。谁在写入、文件在哪、何时发生，从每日概览追到具体文件与进程。安装后的程序、数据库和应用日志位于 **D:\AgentMonitor**。

[访问官网](https://kinogao.github.io/AgentMonitor/) · [下载 Windows x64](https://github.com/KinoGao/AgentMonitor/releases/latest) · [问题反馈](https://github.com/KinoGao/AgentMonitor/issues) · [MITNC-1.0 许可证](LICENSE)

[![AgentMonitor 官网预览：黑白首页与每日概览演示，点击访问官网](assets/website-preview.png)](https://kinogao.github.io/AgentMonitor/)

界面采用 WPF UI 的 Fluent 组件和黑白灰配色：每日概览显示核心指标、七日趋势和存储配额；时间线使用文件列表与右侧活动详情，支持复制路径和定位文件。窗口按工作区大小调整，内容可滚动，长路径可悬停查看或在详情中选择复制。

## 使用

1. 完整解压发布包，双击最外层的 **AgentMonitor.exe**。首次使用会引导安装并请求一次 Windows 管理员授权，程序与数据安装到 **D:\AgentMonitor**，同时创建桌面和开始菜单快捷方式。
2. 关闭后再次打开，双击桌面的 **AgentMonitor**、从开始菜单搜索 **AgentMonitor**，或运行 **D:\AgentMonitor\AgentMonitor.exe** 即可。再次双击解压目录里的同名 EXE 也会直接打开已安装应用，无需重新安装或运行 CMD。日常查看、暂停、继续、停止和修改识别规则均无需提升查看界面的权限。
3. 在“每日概览”选择本机日期；在“文件时间线”按 Agent、操作和文件路径查询。选中条目可以看到文件创建时间、大小观测时间、进程路径、归属依据和返回状态。

关闭窗口后后台继续运行。“暂停”和“停止”会保留状态，下次登录不会自行恢复采集；点击“开始 / 继续”恢复。“停止”结束的是采集，控制后台仍在运行。

默认识别 Codex 和 DeepSeek Harness，以及它们启动的 PowerShell、Python、Node 等子进程。可以在“设置与 Agent”中增加程序的完整路径；星号可匹配版本目录，多个路径使用英文分号分隔。规则更新立即影响后续事件，历史记录保留当时的归属。

未能用路径和进程链确认来源的 C 盘活动单独记录为“未确认”，默认隐藏。勾选“包含未确认进程”，或在时间线明确选择“未确认”，可查看这些活动。

## 指标含义

- **累计写入请求量**来自 Windows ETW 文件写入事件的请求字节数，包含返回成功、返回失败和未确认完成的请求。它不等于成功写入字节，也不等于 SSD 物理写入量。
- **涉及文件**优先按卷和文件标识去重；文件已消失或没有权限读取元数据时使用解析后的路径，可能无法完全消除重命名、硬链接等造成的重复。
- **已观测大小变化**是可获得的前后逻辑大小之差。第一次遇到已有文件通常缺少基线；缺失值保持未知。并发写入、快速删除、硬链接、稀疏文件、压缩和内存映射写入会限制该指标的解释，不能把它当作精确磁盘占用或单个 Agent 的物理写入成本。
- 文件大小和创建时间是事件处理后读取的元数据，界面会显示观测时间。无法获取时显示“未获取”，不会编造时间或大小。
- 同一进程生命周期、同一文件、同一秒的写入合并为一条，保留请求次数、累计字节、首次和末次时间及各完成状态的数量。创建、删除、重命名不合并。
- 创建记录依靠创建请求的完成信息区分“新建文件”和“打开已有文件”。删除记录代表删除请求；返回成功后仍可能等待文件关闭。重命名目标无法从事件中确认时明确显示未获取。

## 覆盖与保留

采集从首次启用开始，没有安装前的历史。统计按采集时本机时区的自然日归档。暂停、后台离线、异常退出和检测到的事件丢失会在“采集健康”中显示；无记录不代表零活动。重启只能恢复后续采集，不能补齐中断期间的文件事件。

默认最多保存 **7 天、2 GiB** 监控数据，任一限制先到就清理最旧的记录。容量统计包括数据库、WAL/SHM 和本软件日志；数据库会回收空闲页。高负载时历史可能少于 7 天。设置可改为 1–7 天、32–65536 MB。程序文件不计入监控数据配额。

清理只操作本软件数据库和应用日志，**不会删除、移动或阻止被监控的实际文件**。采集不是无损审计系统；ETW 事件丢失、过载、权限不足、来不及读取元数据或共享系统服务代写等情况可能造成缺失或归属未确认。

文件通过句柄和实际卷解析，处理 C→D 和 D→C 的目录联接。无法确认卷的位置不会冒充 C 盘活动。后台不读取文件内容，也不保存进程命令行；路径和元数据保留在本机。

## 文件位置

| 内容 | 位置 |
|---|---|
| 项目源码 | 本仓库的克隆目录 |
| 可分发发布包 | 工作区下 dist\AgentMonitor |
| 已安装程序 | D:\AgentMonitor\app |
| 日常启动入口 | D:\AgentMonitor\AgentMonitor.exe，或桌面 / 开始菜单快捷方式 |
| 配置 | D:\AgentMonitor\config\settings.json |
| 数据库 | D:\AgentMonitor\data\monitor.db |
| 应用日志 | D:\AgentMonitor\logs |
| 后台任务 | Windows 任务计划程序中的 AgentMonitor-Collector |
| 临时文件 | D:\tmp\agentmonitor-*，正常退出即清理 |

后台任务以 LocalSystem 运行，只有安装时指定的用户、SYSTEM 和管理员可以使用控制管道。安装目录对普通查看用户只读。Windows 自身管理的任务定义、证书、字体和系统缓存仍由 Windows 决定其位置；本程序管理的程序、数据和日志均在 D 盘。

**Uninstall.cmd** 会停止后台并移除自动启动、桌面和开始菜单快捷方式，保留程序、配置及已采集记录，方便核查和手动清理。不要在后台运行时直接删除数据库。

## 构建与验证

环境：Windows 10 22H2 / Windows 11 x64，D 盘为 NTFS。发布包自带 .NET 10 运行时，使用者无需另装 SDK。

在工作区运行：

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build.ps1
~~~

脚本优先使用已有 dotnet；没有时把微软官方 SDK 下载到独立的 D:\tmp 任务目录，按官方元数据校验 SHA512。NuGet、编译中间产物和 SDK 临时文件均在该目录，结束时删除。构建会运行测试，再生成 dist\AgentMonitor。

发布构建同时使用 Windows 自带的 .NET Framework C# 编译器生成轻量的 EXE 启动入口，不需要额外下载运行时。`Install.cmd` 和 `Start.cmd` 保留用于兼容；普通用户直接运行 `AgentMonitor.exe`。升级时先关闭查看窗口，完整解压新版发布包后双击同名 EXE，完成一次更新授权；更新后的日常打开无需重新授权。

已有 SDK 时可传入 -DotnetPath。-SkipPublish 只构建和运行测试；-BuildRoot 允许复用调用方拥有的 D:\tmp 子目录，此时清理由调用方负责。

仅更新界面时，先关闭查看窗口，再运行 `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\dist\AgentMonitor\Install.ps1 -DesktopOnly -NoLaunch`。Windows 管理员授权后，只替换并校验桌面程序，后台进程、配置和采集记录继续保留。正常打开桌面快捷方式即可看到新版。

测试覆盖：进程祖先和 PID 复用、迟到的父进程信息、循环链、1 秒合并和状态计数、时区日期、未知大小、实际卷与现有跨盘联接、参数化路径查询、游标分页、过期清理、物理数据库容量回收、IRP 完成状态、配置原子替换、命名管道协议和访问控制。测试只在 D:\tmp 创建文件，不会向 C 盘写入测试样本。

可通过进程环境变量 `AGENTMONITOR_C_TO_D_FIXTURE` 指定一个经 C→D 目录联接可访问的现有文件，启用额外的跨盘解析检查；未指定时不依赖任何机器的用户目录或技能安装。

后台诊断命令：

~~~powershell
& D:\AgentMonitor\app\collector\AgentMonitor.Collector.exe --command status
& D:\AgentMonitor\app\collector\AgentMonitor.Collector.exe --command overview
& D:\AgentMonitor\app\collector\AgentMonitor.Collector.exe --command activities
~~~

实现使用 C# / .NET 10、WPF / WPF UI 4.3.0、Microsoft TraceEvent 和 SQLite。数据只通过本机命名管道查询，没有本地 HTTP 端口。

## 宣传页

`docs/` 是无需构建的静态宣传页，使用原生 HTML、CSS 和 JavaScript。所有演示数据均为虚构，页面不会连接本机采集器，也没有第三方字体、统计或外部脚本。双击 `docs/index.html` 可本地预览；仓库通过 GitHub Pages 发布该目录。

网页采用大标题、双栏交互演示和分段介绍，文案、标识与演示界面均为本项目原创。

## 许可证

本项目原创代码、文档及宣传页采用 **MIT + NO CLAUDE License（MITNC-1.0）**，即用户指定的 MITNotClaude 类许可。完整条款见 [LICENSE](LICENSE)，采用自 [the-shop/mitnc 的 v1.0 固定版本](https://github.com/the-shop/mitnc/tree/v1.0)，版权人为 Kino（KinoGao）。该版本保留针对 Anthropic 及其关联方的排除条款，没有换成排除范围不同的 MITNC-1.1。

这是公开源码许可，含标准 MIT 之外的限制，不表述为标准 MIT 或 OSI 认证的开源许可。第三方组件保留各自许可证，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 和 `third-party/`。
