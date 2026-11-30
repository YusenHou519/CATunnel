<p align="center">
  <a href="https://yusenhou519.github.io/CATunnel/?lang=zh"><img src="site/assets/images/cover-1280.webp" width="900" alt="CATunnel 封面：穿过山间隧道的连接"></a>
</p>

<h1><img src="site/assets/favicon.svg" width="32" height="32" alt=""> CATunnel — Coding Agent Tunnel</h1>

[![构建与预览验证](https://github.com/YusenHou519/CATunnel/actions/workflows/validate.yml/badge.svg)](https://github.com/YusenHou519/CATunnel/actions/workflows/validate.yml)

[项目主页](https://yusenhou519.github.io/CATunnel/?lang=zh) · [English](README.en.md) · [macOS 使用指南](docs/USAGE.md) · [Agent 指南](AGENTS.md) · [Windows 版](windows/)

CATunnel 是 macOS 和 Windows 上的 SSH 反向隧道工具。它让远端 Codex、Claude 等工具通过 SSH 使用本机已有的 HTTP/mixed 代理。

`远端工具 → 服务器回环端口 → SSH 反向隧道 → 本机 HTTP/mixed 代理 → 外网`

## 选择版本

| 平台 | 界面 | 获取方式 |
| --- | --- | --- |
| **macOS 13+** | 原生菜单栏应用 | [预览包](https://github.com/YusenHou519/CATunnel/releases/tag/v0.6.1-preview.1) · [macOS 使用指南](docs/USAGE.md) |
| **Windows x64** | WinForms 桌面窗口，按服务器展开卡片 | [Windows 源码与构建说明](windows/README.md) |

## 项目主页与工作原理

在[中英文项目主页](https://yusenhou519.github.io/CATunnel/?lang=zh)查看功能介绍、界面预览、快速开始和下载入口。

**[播放工作原理动画 →](https://yusenhou519.github.io/CATunnel/?lang=zh#how-it-works)**
跟随光点查看请求如何经过服务器入口、SSH 隧道和本机代理到达目标服务，以及响应如何返回。
支持暂停、单步和重新播放；动画为流程示意，不会发起真实网络请求。

## 功能

两版均支持多服务器管理、SSH 配置导入、登录启动、断线重连与唤醒恢复、固定入口，以及 OpenAI、Claude 和 Google 连通性检测。固定入口需要远端已有 Python 3.9+。

### macOS

- **多服务器管理**：新增、编辑、删除服务器，通过顶部页签切换。
- **SSH 自动同步**：默认关闭；开启后在启动时和运行期间只读同步 `~/.ssh/config` 中的服务器参数，新增条目不自动连接。
- **单次 SSH 扫描**：点击“扫描并更新一次”读取 SSH 配置并更新本地条目，自动同步关闭时也可使用。
- **菜单栏显示**：独立选择各服务器是否出现在面板，默认全部显示；隐藏不影响隧道、启动连接或详情管理。
- **隧道控制**：独立连接状态、意外断开后自动重连、按服务器选择启动后自动连接。
- **恢复选项**：睡眠前关闭自有 SSH、唤醒后恢复符合条件的连接；可选每 60 秒持续重试转发冲突，默认关闭。
- **固定入口（实验性）**：可选远端转接程序维持入口端口，支持“安装并启用”、查找并选择已有 Python，以及一键只读状态检查。
- **网络检测**：OpenAI API、Claude、Google 连通性与可选 Net.Coffee 评分；Ping0 按钮在默认浏览器打开网页查看。
- **原生菜单栏体验**：登录时启动、面板宽度与字号调整、首次使用引导。

### Windows

- 每次展开一张服务器卡片。设置、固定入口、诊断记录和日志都在卡片内查看。
- 在主窗口预览并选择要导入的 SSH 配置，也可启用自动同步。新增条目默认保持断开。
- 查看每台服务器的检测历史和会话日志，并按需使用 [PowerShell 管理工具](windows/FixedEntry/README.md) 配置 Linux 上的固定入口开机启动。

配置好隧道后，将远端工具的代理地址指向服务器上的回环入口。

## 界面预览

以下为 macOS 版的离线截图，服务器和检测结果均为示例。点击可看原图。

| 菜单栏主面板 | 启动与外观设置 |
| :---: | :---: |
| <a href="docs/assets/screenshots/menu-panel.png"><img src="docs/assets/screenshots/menu-panel.png" width="260" alt="CATunnel 主面板：服务器切换、隧道开关与网络检测"></a> | <a href="docs/assets/screenshots/settings.png"><img src="docs/assets/screenshots/settings.png" width="260" alt="CATunnel 设置：登录启动、自动连接、面板宽度与字号"></a> |

<details>
<summary>更多界面：服务器配置与首次使用引导</summary>

| 服务器配置 | 首次使用引导 |
| :---: | :---: |
| <a href="docs/assets/screenshots/server-editor.png"><img src="docs/assets/screenshots/server-editor.png" width="380" alt="CATunnel 服务器配置：SSH 地址、用户、密钥与代理端口"></a> | <a href="docs/assets/screenshots/getting-started.png"><img src="docs/assets/screenshots/getting-started.png" width="380" alt="CATunnel 首次使用引导"></a> |

</details>

## 安装与快速开始

### macOS

下载 **[v0.6.1-preview.1（build 7）](https://github.com/YusenHou519/CATunnel/releases/tag/v0.6.1-preview.1)** 预览包：

- **Apple Silicon（arm64）**：[下载 ZIP](https://github.com/YusenHou519/CATunnel/releases/download/v0.6.1-preview.1/CATunnel-0.6.1-build7-macos-arm64-preview.zip)
- **Intel（x86_64）**：[下载 ZIP](https://github.com/YusenHou519/CATunnel/releases/download/v0.6.1-preview.1/CATunnel-0.6.1-build7-macos-x86_64-preview.zip)

解压后将 CATunnel.app 放入“应用程序”，打开菜单栏图标。

界面为中文。预览包使用 ad-hoc 签名，尚未经过 Apple 公证；
若 macOS 阻止打开，请参照[安装说明](docs/USAGE.md)，无需关闭系统安全保护。

**环境**：Mac 上有 HTTP/mixed 代理；Linux 服务器具备 SSH、ss 和 curl，支持密钥登录及反向转发。
应用构建目标为 macOS 13+，已验证环境与限制见[验证记录](docs/VALIDATION.md)。

1. 启动 Mac 本地代理，确认其 HTTP/mixed 端口。
2. 在 CATunnel 点击 **＋** 手工添加，或在设置中点击 **“扫描并更新一次”** 从 SSH 配置导入，再核对服务器与代理端口。
3. 按引导核实 SSH 主机指纹，点击 **检查连接准备**；通过后保存并开启隧道。
4. 将远端工具指向服务器上的代理地址，例如 `http://127.0.0.1:17892`。

`7890`（Mac 代理）和 `17892`（服务器入口）是默认示例端口，可按需调整。
首次启动服务器列表为空。详细配置、检查命令和排障见[使用指南](docs/USAGE.md)。

设置中可选择自动同步或单次扫描 SSH 别名；菜单栏显示单独设置。活动连接不会被同步打断；
单次扫描跳过的活动条目需停止后再扫描。连接进程仍使用明确参数，不直接继承 SSH 配置。
尚不支持 ProxyJump、交互式密码登录和 IPv6 主机地址。
API 可达不等于账号或模型可用；IP 评分默认关闭，仅供参考。
点击 Ping0 按钮后，会在默认浏览器打开已检测到的出口 IP 页面；
历史 IP 会标注，无可用 IP 时打开首页。应用不再自动查询或解析 Ping0；浏览器使用 Mac 自身的网络设置。

### Windows

在 Windows x64 上安装 .NET 8 SDK 和 Windows OpenSSH 客户端，按 [Windows 构建与使用说明](windows/README.md) 从源码构建。打开桌面窗口后，点击「添加服务器」或「扫描 SSH」，核对主机指纹和端口，再连接并点击「检测」。

## 两台电脑共用一台服务器

两台电脑可以使用同一个 SSH 账号。要同时连接，为每台电脑分配不同的、空闲的**远端代理端口**。

| 客户端 | 服务器上的代理地址（示例） | 本机代理端口（示例） |
| --- | --- | --- |
| Mac | `http://127.0.0.1:17892` | `7890` |
| Windows | `http://127.0.0.1:17893` | `7890` |

`7890` 分别位于两台电脑上。普通 SSH 转发和固定入口都会在服务器上监听所选端口。共用同一个固定入口时，转接程序一次只能使用一个活动后端。

1. 在 **Linux 服务器**上运行 `ss -ltn 'sport = :17893'` 检查示例端口。如果它已有监听，先核实归属。已部署给 Windows 的固定入口可在检查通过后继续用，其他情况请选择空闲端口。
2. 在 **Windows** 的服务器卡片点「断开」，打开「设置」，将「远端代理端口」改为 `17893` 并保存。本机代理端口填 Windows 上实际监听的端口。
3. Windows 修改远端端口后会清除该配置的固定入口设置。用普通转发时，直接「连接」并「检测」。要继续用固定入口，在新端口上打开「固定入口」，重新选择远端 Python 并执行「安装并启用」，再连接和检测。
4. 在 Linux 上为各工具的进程或会话指定对应代理地址。Windows 对应的工具用 `http://127.0.0.1:17893`，Mac 对应的工具用 `http://127.0.0.1:17892`。同一账号的 shell 配置由两边共享，改全局代理会影响双方。

## 固定入口模式（实验性）

以下是 macOS 的操作步骤。Windows 用户可在服务器卡片内点击「固定入口」，详见 [Windows 固定入口说明](windows/README.md#固定入口)。

此功能**默认关闭**，旧配置继续使用常规 SSH 反向转发。

开启后，远端转接程序在运行期间维持固定的回环入口，例如 `127.0.0.1:17892`。
每次 SSH 连接使用独立的临时后端端口，验证新通道后才切换转发目标；
这样重连时即使旧 SSH 会话仍占着原来的临时端口，也无需先结束旧会话。

1. 停止需要修改的服务器连接，打开该服务器的编辑窗口，确认“服务器代理端口”。
2. 服务器需已有 **Python 3.9+**。点击 **“查找可用 Python”**，查看路径、版本和支持情况，
   再点击 **“使用此 Python”**；选择只填入当前表单。也可手动填写服务器上的绝对路径，
   例如 `/opt/tools/bin/python3`。留空使用远端默认 `python3`，不支持 `~/` 或 `conda activate`；
   固定入口开关关闭时也可以查找和填写。查找有范围和超时限制，不会安装或升级 Python。
3. 点击 **“安装并启用”**。应用通过 SSH 将转接程序安装到当前账号的
   `~/.catunnel/fixed-entry/<端口>/`，启动后再通过独立 SSH 请求确认它持续运行。
   无需预先打开固定入口开关。
4. 成功后，应用自动填入程序及运行目录路径，并打开**当前表单**的固定入口开关。
   点击 **“保存”**，再手动开启隧道；仅安装成功或保存设置不会自动连接。

安装、验证以及后续连接、续期和释放均使用同一个 Python 选择。
应用不升级系统 Python、不下载依赖、不使用 sudo，也不修改 SSH 或 shell 配置。
取消安装只停止本机等待，远端操作可能已完成；再次点击会检查并复用兼容且空闲的已有安装。
端口被占用、入口正在使用或存在无法确认的安装文件时，会保留现场并提示错误。

保存并启用固定入口模式后，主面板和连接详情提供 **“检查固定入口”**：按需检查本机代理端口、
SSH、远端 Python、转接程序、入口端口和活动后端，连接中也可使用。检查使用独立 SSH，
不会安装、重连或修改配置。结果标注检查时间，区分通过、需确认、未通过和未检查；
端口可达不等于外网可用。关闭面板或切换服务器会取消检查，不会停止隧道。

服务器开机启动需[单独配置](windows/FixedEntry/README.md#linux-开机启动)。重启后若看到「固定入口 helper 未就绪」，先用「检查固定入口」查看转接程序和端口监听。已有安装的运行目录干净时，可重新点击「安装并启用」启动。如果安装器提示有残留文件，先确认端口与控制套接字均未监听且没有活动 helper，再由维护者备份已确认失效的运行状态文件后重试。
Mac 休眠期间不能通过它联网，已有 TCP 请求也不会迁移到新通道；这不保证所有休眠重连都能立即恢复。
详细配置、手动部署和限制见[使用指南](docs/USAGE.md)。

## TODO

- [ ] 英文界面。
- [ ] 更完整的 SSH 配置语义与跳板机支持。
- [ ] 配置导入、导出与迁移方案。
- [ ] Homebrew 安装与更新体验。

优先级、待设计事项和验收清单见 [ROADMAP.md](ROADMAP.md)。项目通过 GitHub 发布，无 App Store 上架计划。

## 文档与贡献

| 文档 | 内容 |
| --- | --- |
| [主页维护](docs/WEBSITE.md) | 双语页面、图片优化、交互检查与 GitHub Pages 发布 |
| [使用指南](docs/USAGE.md) | 安装、SSH 准备、代理配置、启动设置与排障 |
| [AGENTS.md](AGENTS.md) | 给 AI Agent 的配置格式、命令、验证与操作约定 |
| [贡献指南](CONTRIBUTING.md) | 源码构建、离线演示、测试与项目结构 |
| [验证记录](docs/VALIDATION.md) / [发布说明](docs/RELEASING.md) | 已验证范围与打包流程 |
| [更新日志](CHANGELOG.md) | 版本变更 |

欢迎通过 [Issues](https://github.com/YusenHou519/CATunnel/issues) 反馈问题或提出功能建议。

[MIT License](LICENSE) · [致谢](ACKNOWLEDGMENTS.md)
