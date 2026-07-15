# AoE2 Replay Desk

[![Release](https://img.shields.io/github/v/release/Huoyuuu/aoe2-replay-desk?display_name=tag&sort=semver)](https://github.com/Huoyuuu/aoe2-replay-desk/releases/latest)
[![Build](https://github.com/Huoyuuu/aoe2-replay-desk/actions/workflows/release.yml/badge.svg)](https://github.com/Huoyuuu/aoe2-replay-desk/actions/workflows/release.yml)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4)

一个轻量的 Windows《帝国时代 II：决定版》录像批量下载器。粘贴 `aoe.ms` 或
AoE2Insights 比赛链接后，程序会自动下载、解压并安装 `.aoe2record`。

**[下载最新版 AoE2ReplayDesk.exe](https://github.com/Huoyuuu/aoe2-replay-desk/releases/latest/download/AoE2ReplayDesk.exe)**

![AoE2 Replay Desk 界面](assets/aoe2-replay-desk.png)

## 功能

- 批量粘贴多个录像链接，单条失败不会中断整个队列
- 支持 `aoe.ms/replay`、AoE2Insights 比赛页和微软 AoE 录像接口
- 自动下载 ZIP，并安装其中全部 `.aoe2record`
- SHA-256 内容去重，同名不同内容不会覆盖已有录像
- 后台下载、实时进度、取消任务、活动记录和一键打开目录
- 严格限制 ZIP 大小，并拒绝路径穿越和符号链接

默认保存目录：

```text
C:\Users\<用户名>\Games\Age of Empires 2 DE\<SteamID>\savegame
```

## 使用方法

1. 从 [Releases](https://github.com/Huoyuuu/aoe2-replay-desk/releases/latest) 下载
   `AoE2ReplayDesk.exe`。
2. 粘贴一个或多个录像链接。
3. 确认游戏存档目录，点击“开始下载”。

支持的链接示例：

```text
https://aoe.ms/replay/?gameId=490547917&profileId=251265
https://www.aoe2insights.com/match/490547917/
```

## 系统要求

- Windows 10 或 Windows 11
- 系统 .NET Framework 4.8 系列
- 无需安装 Python，无需额外 DLL

当前 EXE 约 36 KiB。程序使用 Windows 自带运行库，因此仓库中只保存源码，不提交构建产物。

## 从源码构建

```powershell
powershell.exe -NoLogo -NoProfile -File .\build-native.ps1
```

输出文件：

```text
release\AoE2ReplayDesk.exe
```

## 自动发布

推送 `native/**/*.cs`、`build-native.ps1` 或发布工作流到 `main` 后，GitHub Actions 会：

1. 在 `windows-latest` 上编译 EXE。
2. 检查 EXE 不超过 200 KiB。
3. 生成 SHA-256 校验文件。
4. 更新 `latest` Release 并覆盖上传最新 EXE。

最新版始终可以通过固定地址下载：

```text
https://github.com/Huoyuuu/aoe2-replay-desk/releases/latest/download/AoE2ReplayDesk.exe
```
