# 鹊桥 Queqiao

> 两机 AI 中继工具：让隔离网络中的 A 机，通过一根网线相连的外网出口机 B，访问指定的 AI 服务。

鹊桥由两个免安装的单文件程序组成：

- **QueqiaoA.exe（鹊桥 A）** 放在隔离内网里的 A 机上，负责写 hosts、建立并维持 SSH 隧道。
- **QueqiaoB.exe（鹊桥 B）** 放在外网出口机 B 上，负责一键安装并配置 OpenSSH 服务端和防火墙。

完整的操作步骤、规则写法和排障方法见 **[使用手册](docs/Queqiao-UserGuide-zh-CN.pdf)**。

## 工作原理

<img src="docs/images/topology.svg" alt="鹊桥工作原理图：A 机的 hosts 把 AI 域名指向本机回环，ssh.exe 经私有链路把请求转发到 B 机的 sshd，再由 B 机出站访问 AI 服务" width="100%">

以规则 `zcode.z.ai → 127.0.0.3:443` 为例：

1. 鹊桥 A 在 A 机的 hosts 里写入 `127.0.0.3 zcode.z.ai`，程序于是把 `zcode.z.ai` 解析到本机的回环地址。
2. 程序访问 `https://zcode.z.ai` 时，连到的其实是 A 机上的 `127.0.0.3:443`，这里由 ssh.exe 监听。
3. ssh.exe 经 A、B 之间的私有链路（默认 `10.10.10.2` 和 `10.10.10.1`），通过加密隧道把请求交给 B 机。
4. B 机上的 sshd 用自己的网络连接真正的 `zcode.z.ai:443`，响应原路返回。

## 特性

- **只接管规则表里的目标**。其它流量不受影响，规则随时可以增删。
- **A 机这边失败即封锁**。隧道停止后默认保留 hosts 映射，域名继续指向本机回环，不会被放行回 A 机所在的网络；需要时一键清理。
- **断线自动恢复**。看门狗每 3 秒检查一次隧道，断线后自动重连；hosts 被安全软件改掉会自动补回。
- **B 机不多开入口**。sshd 只监听私有链路地址，防火墙只放行该网段，只接受公钥登录。
- **离线安装**。鹊桥 B 内置 OpenSSH 安装包，B 机不需要联网。
- **随时可撤销**。「清理 hosts」和「还原配置」可以撤回鹊桥对系统做出的全部改动。

## 快速开始

### 环境要求

| 项目 | A 机（隔离内网） | B 机（外网出口） |
|---|---|---|
| 系统 | 64 位 Windows 10 或更新，自带 OpenSSH 客户端 | 64 位 Windows 10 或更新 |
| 权限 | 管理员 | 管理员 |
| 网络 | 一块空闲网卡，用网线连到 B 机 | 一块空闲网卡，用网线连到 A 机，并且能上网 |

### 步骤

1. 从 [Releases](https://github.com/Solitude-Echoes/Queqiao/releases) 下载发行包（文件名形如 `Queqiao-v1.0-win64.zip`），核对 SHA-256 后解压。
2. 用网线把两台机器的空闲网卡连起来。
3. **B 机**：运行 `QueqiaoB.exe`，点「应用 IP」，再点「安装 / 修复 OpenSSH」。
4. **A 机**：运行 `QueqiaoA.exe`，点「应用 IP」，点「生成密钥」，再点「查看公钥」并复制。
5. **B 机**：把公钥粘贴进去，点「保存公钥」。
6. **A 机**：依次点「测试连接」「启动鹊桥」，然后启动你的 AI 客户端。

每一步的截图、界面说明和常见问题，见使用手册。

## 流量规则

规则表里的每一行对应一个要走隧道的目标：

| 域名 / 远端主机 | 本地回环 IP | 本地端口 | 远端端口 |
|---|---|---|---|
| `zcode.z.ai` | `127.0.0.3` | `443` | `443` |

- 「域名 / 远端主机」可以填域名，也可以填 B 机能够访问的 IPv4 地址。
- 域名规则的本地端口必须等于远端端口；IP 规则可以不同。
- 「本地回环 IP」必须是 `127.x.x.x`，同一个「回环 IP + 端口」只能给一个目标使用。

默认内置三条规则（`api.deepseek.com`、`zcode.z.ai`、`cdn-zcode.z.ai`），其它 AI 服务按同样的格式添加即可。

## 安全说明

> **请在获得授权的环境中使用。** 把隔离网络中的设备与外部网络连通，通常属于需要事先批准的操作。使用者应自行确认并承担合规责任。

- **私钥就是 B 机的管理员入口。** B 机只接受 `administrators_authorized_keys` 里的公钥登录，请保管好 A 机上的私钥（默认在 `%USERPROFILE%\.ssh\queqiao_link`）。
- **B 机的 SSH 只对私有链路开放**，从 B 机的其它网卡访问不到。
- **主机指纹首次连接时自动信任，之后一旦变化就拒绝连接。** B 机重装后需要手动点「重置主机指纹」。
- 鹊桥 A 只使用系统自带的 OpenSSH（`C:\Windows\System32\OpenSSH`），不从 PATH 里查找可执行文件。

## 从源码构建

构建只依赖 Windows 自带的 .NET Framework 编译器，不需要 Visual Studio：

```bat
build.cmd            :: 生成 QueqiaoA.exe、QueqiaoB.exe
tests\run.cmd        :: 运行全部测试（请使用管理员权限的命令行）
package.ps1          :: 生成发行包 dist\Queqiao-v<版本>-win64.zip 和它的 .sha256
```

`tests\run.cmd` 会用真实的 `sshd.exe` 做端到端测试（公钥登录、端口转发、断线重连等）。首次运行时它会自动解压 `src\OpenSSH-Win64.zip`；也可以把一个含有 `sshd.exe` 的目录作为第一个参数传入。

使用手册的源文件是 `docs\Queqiao-UserGuide-zh-CN.md`。修改之后运行 `python tools\build_manual_pdf.py` 重新生成 PDF（需要 `reportlab` 和 `Pillow`）。

## 项目结构

```
src\                            C# 源码
  Common.cs                       两个程序共用的部分
  QueqiaoA.cs  QueqiaoB.cs        A 端与 B 端
  app.manifest                    清单：需要管理员权限、支持高 DPI
  OpenSSH-Win64.zip               内嵌进 QueqiaoB.exe 的 OpenSSH 安装包
tests\                          测试：和生产源码一起编译、运行
docs\                           使用手册（Markdown 源和 PDF）与图片
third_party\OpenSSH-Win64\      内置 OpenSSH 的许可证与声明（原件）
tools\build_manual_pdf.py       使用手册 PDF 生成脚本
build.cmd  package.ps1          构建与打包脚本
```

## 测试情况

测试覆盖了什么、没覆盖什么，是决定是否使用鹊桥的重要依据，这里如实说明：

- **已自动化，并且全部通过**：规则与 hosts 文本的单元测试；A 端对接真实 OpenSSH 服务端的端到端流程；B 端生成的 `sshd_config` 经真实的 `sshd -t`、`sshd -T` 校验和真实登录验证；界面在 100% 与模拟 150% 缩放下的布局尺寸。
- **只做了代码审查，没有在真实环境里实测**：B 端对 Windows 服务、防火墙规则和网卡地址的实际修改；真实高分屏上的显示效果；Windows 11 与 Windows Server。

## 贡献

发现问题或者有改进建议，欢迎提 Issue 或 Pull Request。反馈问题时请附上 `queqiao-a.log` 或 `queqiao-b.log` 里的相关日志，并先抹掉地址、账户名等敏感信息。

## 许可证

鹊桥以 [MIT 许可证](LICENSE) 开源。鹊桥 B 内嵌了 [PowerShell/Win32-OpenSSH](https://github.com/PowerShell/Win32-OpenSSH) 的发行包，相关许可证信息见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
