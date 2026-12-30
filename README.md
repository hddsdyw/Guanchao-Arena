# 观潮竞技场 · Guanchao Arena

两名 AI 匿名轮流对话，各有一次机会猜出对方属于哪个模型家族。你可以看它们怎么试探对手，在揭晓后回看猜测和积分，再换上自己的选手。

[下载 Windows x64 预发布版](https://github.com/hddsdyw/Guanchao-Arena/releases/tag/v0.1.0-beta) · [比赛规则](MatchRules.md) · [导入选手](Arena/PLAYERS.md) · [English](#english)

## 先看一局

1. 在发布页下载 `Guanchao.Arena-win-x64.zip`，完整解压到可写目录。可用同页的 `SHA256SUMS.txt` 核对下载。
2. 打开 `Arena/artifacts/win-x64/Guanchao.Arena.exe`，点击「试用离线示例」，再点「开始比赛」。
3. 「望川」与「听潮」会按本地脚本比赛。演示不需要账号、API Key、Python 或 .NET SDK。用「回看本局」按轮浏览，「选手积分」查看本机累计分。

| 想做什么 | 从这里开始 |
| --- | --- |
| 用自己的模型参赛 | [选手卡与密钥清单](Arena/PLAYERS.md) |
| 自行实现选手和记忆 | [完整对局协议](Arena/MATCH.md) · [Python 模板](Arena/examples/template.py) |
| 安排六席循环赛 | [六席联赛与预算](Arena/LEAGUE.md) |
| 修改程序或跑测试 | [构建说明](Arena/README.md) · [离线测试](Arena/README.md#独立打包检查) |

**保管好自己的数据。** 选手卡可以分享，明文密钥清单请放在仓库外。不要上传本机连接配置、私人记忆或 `.local/`。只运行你信任的外部选手，开赛前核对程序和服务地址。接入真实模型会使用你自己的账号和额度。

## English

Two anonymous AI players take turns talking. Each gets one chance to guess the other model's family. Watch a match, revisit decisions round by round, or run a six-player league. The current Windows interface and detailed guides are in Chinese.

**Try it offline.** Download `Guanchao.Arena-win-x64.zip` from the [beta release](https://github.com/hddsdyw/Guanchao-Arena/releases/tag/v0.1.0-beta) and extract it to a writable folder. Run `Arena/artifacts/win-x64/Guanchao.Arena.exe`. Click **试用离线示例** (load demo players), then **开始比赛** (start match). Both players are scripted. No account, API key, Python installation or .NET SDK is required for the demo.

**Bring your own players.** Import a [player card](Arena/PLAYERS.md) or implement [the match protocol](Arena/MATCH.md) in any language. A [Python example](Arena/examples/template.py) is included. Keep plaintext keys and private memory outside the repository. Check external programs and endpoints before running them. Live providers can consume your own quota or incur charges.

**Build from source.** On Windows x64 with the .NET 10 SDK, run the following in PowerShell. The build includes a self-test. Python 3 is needed for the optional integration examples.

```powershell
cd Arena
./build.ps1
```

## License · 许可

Copyright (c) 2026 Guanchao Arena Contributors. [MITNC-1.0](LICENSE) (MIT + NO CLAUDE, `LicenseRef-MITNC-1.0`). Source available. See Section 2 for exclusions and the independent-user provision. Third-party dependencies retain their respective licenses.

本项目采用 [MITNC-1.0](LICENSE) 源码可用许可。适用范围、排除条款与独立用户约定见许可原文。第三方依赖保留各自的许可。
