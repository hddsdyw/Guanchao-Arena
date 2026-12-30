# 六席联赛

## 在本机试一轮

在 Windows x64 上用 PowerShell 打开竞技场目录。先按[双人赛说明](MATCH.md)构建或使用已解压的程序，再用 Python 3.12 运行下面的示例。六名选手均由 `custom.py` 扮演。示例中的家族和型号仅为测试标签，不会连接模型。

```powershell
python examples/setup_league.py
```

打开 `artifacts/win-x64/Guanchao.Arena.exe`，点“六席联赛” → “选择联赛配置并开赛”，选择 `.local/league-demo/league.json`。确认运行的是自己的 Python 和示例文件。默认只进行第 1 个赛程轮次，共 3 场。每场的对话轮数按[双人赛规则](../MatchRules.md)单独计算。示例双方都会在最终决定时弃权，方便观察加赛。生成器不会覆盖旧配置。移动程序或 Python 后需重新核对绝对路径。

## 只排赛程或运行比赛

`--schedule` 只解析名单并生成 5 轮、15 场的单循环赛程，每对选手相遇一次。返回 `arena.league.schedule.v1`。它不启动选手。下面的命令从 PowerShell 执行，输出放在示例目录。

```powershell
$exe = (Resolve-Path .\artifacts\win-x64\Guanchao.Arena.exe).Path
$demo = (Resolve-Path .\.local\league-demo).Path
$job = Start-Process -FilePath $exe -ArgumentList '--schedule',('"' + $demo + '\roster.json"') -Wait -PassThru -RedirectStandardOutput "$demo\schedule.json"
$job.ExitCode
```

`--league` 会真正启动配置中指定的可执行文件。只有确认信任时才运行。接入真实模型前，请先在选手端配置费用上限和授权。不会为你检查账户、余额或网络权限。

```powershell
$job = Start-Process -FilePath $exe -ArgumentList '--league',('"' + $demo + '\league.json"') -Wait -PassThru -RedirectStandardOutput "$demo\result.json"
$job.ExitCode
```

## 配置字段

两个文件都使用 UTF-8 JSON。请先看生成的样例，再按需替换同一位置的选手及其程序。

| 字段 | 用法 |
| --- | --- |
| `seats` | 6 个选手，`id` 互异，每项包含 `name`、`family`、`model`。型号更换应使用新 ID。 |
| `requireThreeMirrors` | 为 true 时要求 3 个家族各 2 席，同一家族两席的型号一致。纯排程默认 false，运行默认 true，建议两份文件写明相同取值。 |
| `players` | 仅运行配置需要。6 个启动项与选手一一对应。每项有 `exe` 的绝对路径和 `args` 数组，通信采用 [arena.match.v1](MATCH.md)。 |
| `families` | 可选的竞猜池，不能为空或重复，必须包含全部参赛家族。 |
| `rounds` | 可选，取 1 至 5 中不重复的整数，按升序运行。省略时执行全部 5 轮，传空数组会被拒绝。 |
| `timeoutSeconds` | 单次响应限时 1 至 60 秒，默认 60。 |
| `maxConcurrency`、`poolConcurrency` | 同时进行的选手调用数和单个共享池的并发上限，范围均为 1 至 6。前者默认 2，后者默认跟随前者。 |
| `seatPools`、`poolBudgets` | 按选手 ID 指定共享池名称，未指定的使用家族名。按池名设置调用次数上限。共用订阅的选手应使用同一个池。 |
| `fixtureCallLimit`、`fixtureBudgets` | 所有场次的默认调用次数上限和按场次编号覆盖的上限。场次编号从 `R1-M1` 至 `R5-M3`。 |
| `seatBudgets` | 按选手 ID 限制本次运行内的调用次数。各类次数上限均为非负整数，0 表示不能调用。 |

一次裁判请求可能对应多个服务商请求。次数上限无法直接限制 Token 或扣款。运行输出为 `arena.league.run.v1`，含赛程、各场状态与得分、并发峰值和预算快照。得分整数以 0.1 分为单位。正常完成返回 0，有未完成场次返回 1，配置或命令被拒绝返回 2。遇到 `uncertainCalls` 或预算中的 `uncertain`，先核对服务商记录。这些调用仍占用本次预算，重新启动联赛会新建对局，不能用于恢复旧局。

裁判归档位于程序旁的 `.local/Matches`。对外展示时使用双人赛的 `--replay 文件 public all`，避免共享完整存档、个人配置和选手记忆。
