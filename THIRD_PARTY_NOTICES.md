# 第三方组件声明

鹊桥自身的代码以 MIT 许可证发布（见 [LICENSE](LICENSE)）。发行包中包含以下第三方组件，它们的许可证与鹊桥的许可证相互独立。

## PowerShell/Win32-OpenSSH

| 项目 | 内容 |
|---|---|
| 组件 | OpenSSH for Windows，发行包 `OpenSSH-Win64.zip`（x64，29 个文件） |
| 版本 | 9.5.0.0p1 Beta |
| 上游项目 | <https://github.com/PowerShell/Win32-OpenSSH> |
| 使用方式 | 以未修改的原始压缩包内嵌在 `QueqiaoB.exe` 中，在 B 机上释放并安装 |
| 源码中的位置 | `src/OpenSSH-Win64.zip` |
| SHA-256 | `bd48fe985d400402c278c485db20e6a82bc4c7f7d8e0ef5a81128f523096530c` |

Win32-OpenSSH 项目以及它所包含的 OpenSSH 组件，按 BSD 许可证或更宽松的许可证发布。随包附带的 `LICENSE.txt` 和 `NOTICE.txt` 是完整的版权与许可声明，本仓库原样保存在：

- [third_party/OpenSSH-Win64/LICENSE.txt](third_party/OpenSSH-Win64/LICENSE.txt)
- [third_party/OpenSSH-Win64/NOTICE.txt](third_party/OpenSSH-Win64/NOTICE.txt)

发行包中这两个文件以 `OpenSSH-Win64-LICENSE.txt` 和 `OpenSSH-Win64-NOTICE.txt` 的名字放在程序旁边。

再分发鹊桥（无论是修改过的还是未修改的）时，请保留这两个声明文件。

## .NET Framework

鹊桥的两个程序运行在 .NET Framework 之上。它是 Windows 的组成部分，不随发行包分发，也不在本声明的范围内。
