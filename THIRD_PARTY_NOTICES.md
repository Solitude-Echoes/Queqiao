# 第三方组件声明

鹊桥自身的代码以 MIT 许可证发布（见 [LICENSE](LICENSE)）。发行包中包含以下第三方组件，它们的许可证与鹊桥的许可证相互独立，彼此之间也相互独立。

## PowerShell/Win32-OpenSSH

| 项目 | 内容 |
|---|---|
| 组件 | OpenSSH for Windows，发行包 `OpenSSH-Win64.zip`（x64，29 个文件） |
| 版本 | 9.5.0.0p1 Beta |
| 上游项目 | <https://github.com/PowerShell/Win32-OpenSSH> |
| 使用方式 | 以未修改的原始压缩包内嵌在 `Queqiao.exe` 中，在 B 机上释放并安装 |
| 源码中的位置 | `src/OpenSSH-Win64.zip` |
| SHA-256 | `bd48fe985d400402c278c485db20e6a82bc4c7f7d8e0ef5a81128f523096530c` |

Win32-OpenSSH 项目以及它所包含的 OpenSSH 组件，按 BSD 许可证或更宽松的许可证发布。随包附带的 `LICENSE.txt` 和 `NOTICE.txt` 是完整的版权与许可声明，本仓库原样保存在：

- [third_party/OpenSSH-Win64/LICENSE.txt](third_party/OpenSSH-Win64/LICENSE.txt)
- [third_party/OpenSSH-Win64/NOTICE.txt](third_party/OpenSSH-Win64/NOTICE.txt)

发行包中这两个文件以 `OpenSSH-Win64-LICENSE.txt` 和 `OpenSSH-Win64-NOTICE.txt` 的名字放在程序旁边。

## mihomo

| 项目 | 内容 |
|---|---|
| 组件 | `mihomo.exe`，TUN 进程模式使用的流量引擎 |
| 版本 | v1.19.35（`mihomo-windows-amd64-compatible` 构建） |
| 上游项目 | <https://github.com/MetaCubeX/mihomo> |
| 许可证 | **GNU General Public License v3.0**（与鹊桥的 MIT 许可证不同） |
| 使用方式 | 以未修改的独立程序随发行包放在 `bin\mihomo.exe`。鹊桥启动它时传入一份自己生成的配置文件，并通过它的本机控制接口读取流量数字；两者是各自独立的程序，鹊桥的代码不包含、不链接 mihomo 的任何代码 |
| 源码 | 上游项目对应标签的源码：<https://github.com/MetaCubeX/mihomo/releases/tag/v1.19.35> |
| SHA-256 | `c9fd94ddd922bbf0151d046f3b3db4f4be02da9f8bfc32cf288acde0cd507f27` |

mihomo 按 GPL-3.0 发布。本仓库原样保存其许可证全文：[third_party/mihomo/LICENSE](third_party/mihomo/LICENSE)。发行包中它以 `mihomo-LICENSE.txt` 的名字放在程序旁边。

**mihomo 不进本仓库**：`package.ps1` 打包时从上游的官方发布页下载，核对压缩包的 SHA-256（`ef7dd4dfd66a3c0f89325b6a69a946ca0962f5419c2e35df70d64647cde5dc6a`）后再放进发行包。鹊桥运行前会再次核对 `bin\mihomo.exe` 的哈希，与发行时不一致的文件不会被启动。

TUN 进程模式是可选功能：发行包里没有 `bin\mihomo.exe` 时，鹊桥的其余功能照常工作，只是 TUN 进程模式不可用。

## Wintun

| 项目 | 内容 |
|---|---|
| 组件 | `wintun.dll`（x64），TUN 进程模式用来创建虚拟网卡的驱动库，由 mihomo 加载 |
| 版本 | 0.14.1 |
| 上游项目 | <https://www.wintun.net/> |
| 许可证 | WireGuard LLC 的「预编译二进制许可」（Prebuilt Binaries License） |
| 使用方式 | 以未修改的原始文件随发行包放在 `bin\wintun.dll`，与 `bin\mihomo.exe` 在同一目录 |
| SHA-256 | `e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce` |

该许可证允许在满足其条款的前提下，把 `wintun.dll` 随「仅通过其公开接口（`wintun.h`）使用它」的其它软件一起分发，条件是保持文件原样、保留声明、不用 WireGuard 的名义为衍生产品背书。鹊桥正是以这种方式分发它：文件原样放在 `bin\` 目录里，没有嵌进 exe，也没有改动。许可证全文原样保存在 [third_party/wintun/LICENSE.txt](third_party/wintun/LICENSE.txt)，发行包中它以 `Wintun-LICENSE.txt` 的名字放在程序旁边。

和 mihomo 一样，`wintun.dll` 由 `package.ps1` 从 <https://www.wintun.net/builds/wintun-0.14.1.zip> 下载（压缩包 SHA-256 `07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51`），不进本仓库。

## 再分发时的要求

再分发鹊桥（无论是修改过的还是未修改的）时，请保留随发行包附带的全部声明文件：`OpenSSH-Win64-LICENSE.txt`、`OpenSSH-Win64-NOTICE.txt`、`mihomo-LICENSE.txt`、`Wintun-LICENSE.txt`，以及鹊桥自己的 `LICENSE`。

如果去掉了 `bin\mihomo.exe` 和 `bin\wintun.dll`（例如只需要域名规则功能），相应地也应当去掉 `mihomo-LICENSE.txt` 和 `Wintun-LICENSE.txt` 这两份声明。

## .NET Framework

鹊桥运行在 .NET Framework 之上。它是 Windows 的组成部分，不随发行包分发，也不在本声明的范围内。
