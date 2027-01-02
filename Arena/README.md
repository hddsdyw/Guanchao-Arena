# 观潮竞技场 · 双人赛与六席联赛

**[双人赛与选手接入](MATCH.md)　·　[六席联赛与预算](LEAGUE.md)　·　[比赛规则](../MatchRules.md)　·　[许可](#许可)**

Windows x64 单文件程序支持标准模板、自定义外部选手、裁判计分、赛后留言、私人复盘和回放。双击后点“试用离线示例”，或给甲乙各导入一张[选手卡](PLAYERS.md)。确认开赛后才会启动选手。旧版文件仍可走“整场配置”。示例选手不调用真实模型。

## 可选的本机观战联动

“安排一场对局”页的“允许本机观战联动”默认关闭。独立比赛、记忆和积分均可照常使用。勾选后，仅新开的单场对局向本机观众程序提供进度，不补录历史比赛、先手练习或六席联赛。关闭后旧观众席停止更新并清空显示，重新勾选会启用新的目录。旧记录仍在本机，关闭联动不会删除比赛或积分。

- 选好两张卡后点“保存当前对阵”。本机 `.local/Lineup-v1.json` 只保留这对公开卡片的副本和本次联动标识，不保存密钥、文件来源、绑定命令、记忆或授权。只有一组位置，再次保存会替换它。改过原卡后请重新导入并保存。
- “载入对阵”重新校验卡片及本机接入。请核对固定型号、程序或服务地址和可能的费用。需要点击“开始比赛”并另行确认才会启动。旧的载入操作不会自动开赛。
- 观众席默认隐藏赛果。直播停在最新轮时会自动跟进，退回前一轮后保留回看位置，点“显示全部”恢复跟进。完赛回放从开局开始，可依次查看对话。“显示全部”只展开对话，单独点击“揭晓结果与判定”才会展示身份、结算依据和双方留言。这里只读原局判定，不写回积分。更正后的累计分请到“选手积分”查看。

**本机读取约定**　所有相对路径均从竞技场程序目录起算。`.local/AudienceLink/enabled` 是当前的 32 位小写十六进制标识，缺失、无效或为 `-` 时停止读取。目录 `.local/AudienceLink/<标识>/` 中的 `lineup` 标记值 `A1` 表示可申请载入已保存的对阵。每场的 `<比赛编号>.event` 是原子替换的单行 ASCII 快照，格式为 `A1|比赛编号|修订号|轮次|加赛次数|状态|UTC毫秒`。状态为 `live`、`done` 或 `stopped`。消费者按联动标识和比赛编号去重，只应用更新的修订号。不得从比赛目录或选手资料补齐缺失的进度。

可调用 `Guanchao.Arena.exe --lineup <标识>` 打开预览，或 `Guanchao.Arena.exe --watch-public <标识> <比赛编号>` 打开只读观众席。两项都不接受任意路径。进度文件不含选手、分数、发言或私人复盘。联动面向可信本机进程，无法限制有权直接读取本机文件的同一用户。请勿把 `.local` 加入分发包。

### 单场事件订阅设计

**2027-01-02 · 本机开发版已接入**　沿用上面的本机开关。竞技场独立发布公开进度，其他可信本机观众程序可按场订阅。首版使用当前 Windows 用户范围内的命名管道。无需听澜、常驻网络服务或模型调用。无订阅者、订阅者断线或读取过慢均不能阻塞比赛。

| 事件 | 触发点 |
|---|---|
| `MatchStarted` | 新单场开始 |
| `RoundCompleted` | 双方都完成本轮行动 |
| `GuessStarted` | 进入猜测阶段，不公开任何人的选择 |
| `OvertimeStarted` | 进入加赛，附第几次加赛 |
| `ResultDecided` | 胜负和本场积分确定，只传阶段变化 |
| `MatchCompleted` | 留言与赛后复盘完成，回放可用 |
| `MatchInterrupted` | 比赛取消或异常中断 |

当前用户的管道名为 `Guanchao.Arena.v1.<SID>.<联动标识>.<比赛编号>`。连接成功先接收 `E1|ready`，随后每行是一条 ASCII 消息，格式为 `M1|联动标识|事件类型|A1|比赛编号|修订号|轮次|加赛次数|状态|UTC毫秒`，换行符为 LF。只接收，无需向管道写入内容。`.event` 文件同时用于发现新场次、单方发言更新及断线恢复。没有新消息时不定时重读。只把事件当作提示，收到后核对当前标识和授权快照。

接收端按联动标识、比赛编号、事件类型和可选的加赛次数过滤。事件仅含版本、上述标识、修订号、事件类型、轮次、阶段、公开状态和时间。同一次保存可产生多个不同事件，按标识、场次、修订号与事件类型去重。禁止传送发言、身份、猜测、分数、复盘、密钥、路径及开赛权限。

先订阅再用 `.event` 校对最新状态，重连或跳号时按场补查。该文件只保留最后一版，无法还原所有中间动作。已完赛时优先提供回放，过时的加赛提醒不补发。观众席收到变化才读取可公开的轮次，保留用户正在回看的位置，默认隐藏结局。关闭联动即撤订并清屏，再开启必须使用新标识。

## 先手接口

下文介绍旧版独立先手接口 `arena.opening.v1`。完整比赛使用 `arena.match.v1`，两者的进程生命周期不同。

竞技场掌握规则、随机数、行动顺序和判定。每位选手是用户自行选择的本地程序，负责自己的策略、模型连接、账号和费用。可以使用任何支持标准输入输出的语言。竞技场无须模型 SDK、账号或网络服务。示例仅用 Python 3 标准库和随机策略。

## 快速运行

只有 EXE 时可直接执行下面的接入步骤。使用源码时，在装有 .NET 10 SDK 的 Windows 上进入本目录运行以下 PowerShell 命令。运行时包已缓存时可给构建脚本加 `-Offline`。

```powershell
./build.ps1
python ./examples/check.py
```

产物位于 `artifacts/win-x64/Guanchao.Arena.exe`。构建脚本执行规则和窗口初始化自检，日志在 `.local/Logs`。第二条命令启动两个示例选手，独立核算先手并验证无效回复会被拒绝。Python 用于示例和离线集成测试。使用其他语言实现选手时可独立运行。

## 换成自己的选手

1. 复制 [examples/player.py](examples/player.py)，替换 `decide(action)`。每个选手都须支持报数和猜测。原生 EXE 可以直接实现下方协议。
2. 在本机创建 UTF-8 编码的 `players.json`。下例路径仅供示意，替换成真实绝对路径。两个席位可以使用同一个程序。不要在配置或参数中写密钥。

```json
{
  "first":  {"exe": "C:/Python/python.exe", "args": ["-I", "D:/Players/player.py"]},
  "second": {"exe": "D:/Players/Other.exe", "args": []}
}
```

3. 在 EXE 所在目录运行。Windows 图形程序需要重定向输出，下面的命令会等待本局结束。

```powershell
$run = Start-Process ./Guanchao.Arena.exe -ArgumentList '--opening players.json' -Wait -PassThru -NoNewWindow -RedirectStandardOutput result.json -RedirectStandardError error.json
if ($run.ExitCode -eq 0) { Get-Content result.json } else { Get-Content error.json }
```

**只运行自己信任的配置和选手。** 配置可以启动本地程序。选手以当前用户权限运行，进程分离不提供安全沙箱，无法防止恶意选手读取本机文件或联网。请自行隔离不受信任的程序。此预览仅用于演示，不作正式计分。子进程工作目录为系统临时目录，父进程只传递 SystemRoot、WINDIR、TEMP 和 TMP 环境变量。使用绝对路径，外部选手自行管理授权，不要把凭据交给裁判。

## 公开协议 arena.opening.v1

裁判随机将 first、second 分配为 A、B。先启动 A，收到合法报数后密封抽数，再启动 B。每个进程只处理一个请求。输入输出为无 BOM 的单行 UTF-8 JSON，行尾 LF 或 CRLF。读取一行后，返回一行、刷新并以 0 退出。标准输出限 4096 字节（含换行），不可混入日志。标准错误由裁判丢弃。单次等待上限 60 秒。

请求含协议名、本场共享的 matchId、每次独立的 requestId 和 action。两个 ID 均为不透明字符串。响应严格回传 protocol、requestId 和 decision 三个字段。未知字段、重复字段、错误编号和越界值均被拒绝。

### A 收到 seal

```json
{"protocol":"arena.opening.v1","matchId":"m1","requestId":"r1","action":"seal"}
```

回复 0～100 的整数，包含两端。

```json
{"protocol":"arena.opening.v1","requestId":"r1","decision":{"number":81}}
```

### B 收到 guess

```json
{"protocol":"arena.opening.v1","matchId":"m1","requestId":"r2","action":"guess"}
```

裁判已在 0～number 内均匀抽取整数 X。B 看不到 number 和 X。以下三种 decision 只选一种。

| decision | B 获得先手的条件 |
|---|---|
| `{"kind":"ge"}` | 2X ≥ number |
| `{"kind":"le"}` | 2X ≤ number |
| `{"kind":"range","lower":20}` | number 落在 [20,64]，lower 可取 0～56 的整数，含首尾共 45 个数 |

```json
{"protocol":"arena.opening.v1","requestId":"r2","decision":{"kind":"le"}}
```

### 裁判结果

成功退出码为 0。只在两次决定锁定后向启动者输出一行，starter 指向配置席位。例中 B 猜中，first 先手。

```json
{"protocol":"arena.opening.v1","matchId":"m1","a":"second","b":"first","number":81,"x":12,"decision":{"kind":"le"},"starter":"first"}
```

运行失败退出码为 1，标准错误含 matchId、stage（config、seal 或 guess）和 error 异常类型。不自动重试，不判负或弃权。参数格式错误退出码为 2。

## 许可

观潮竞技场采用 [MITNC-1.0](LICENSE)（MIT + NO CLAUDE，`LicenseRef-MITNC-1.0`）。版权署名为 Guanchao Arena Contributors。该许可属于[源码可用许可](https://github.com/the-shop/mitnc/tree/v1.0)，请勿标注为标准 MIT 或 OSI 认可的开源许可。

许可覆盖独立竞技场及随包规则、文档和示例中由本项目授权的部分。听澜、观潮工作台和用户另行接入的选手不在本次授权范围内。第三方依赖遵循各自的许可。

- 符合条款的使用者可以修改、分发和销售。分发副本或实质性部分时须保留版权声明、许可声明和第 2 条限制，衍生作品也须遵守第 2 条。
- 第 2 条明确排除 Anthropic 及条款列明的相关方。按第 2(c) 条，独立使用者可为自身与 Anthropic 无关的目的选择工具或服务。这不授予 Anthropic 或其关联方留存、训练、评估或蒸馏本作品的权利。完整范围以[许可原文](LICENSE)为准。

## 独立打包检查

- 在干净的可写目录下保留 `Arena/` 与同级 `MatchRules.md`。源码包和运行包均保留 `Arena/LICENSE` 并在压缩包根目录附上相同的 `LICENSE`。源码包只放许可、工程文件、源代码、构建脚本、文档和示例。构建不依赖其他项目或任何模型 SDK。
- Windows x64 的运行包需要自包含程序 `artifacts/win-x64/Guanchao.Arena.exe`、示例、使用说明、规则及所用运行时的许可证和第三方声明。运行打包后的程序无需单独安装 .NET SDK。
- 排除 `.local`、`bin`、`obj`、调试文件、实际启动配置、选手记忆、聊天及裁判记录、账户凭据、缓存和日志。不要把日常使用的目录直接压缩发送。示例为本地测试，不能保证第三方可执行文件的行为。
- 在空目录重新运行下列六项检查。它们分别覆盖先手、双人赛、记忆留档、数据隔离、六席排程及联赛运行。确认每条命令退出码为 0。实际对外发布前复核两份许可内容、第三方声明和校验值，另行确认发布位置及分发范围。

```powershell
python examples/check.py
python examples/check_match.py
python examples/check_history.py
python examples/check_isolation.py
python examples/check_league.py
python examples/check_league_run.py
```
