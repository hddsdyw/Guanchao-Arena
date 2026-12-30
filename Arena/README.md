# 观潮竞技场 · 双人赛与六席联赛

**[双人赛与选手接入](MATCH.md)　·　[六席联赛与预算](LEAGUE.md)　·　[比赛规则](../MatchRules.md)　·　[许可](#许可)**

Windows x64 单文件程序支持标准模板、自定义外部选手、裁判计分、赛后留言、私人复盘和回放。双击后点“试用离线示例”，或给甲乙各导入一张[选手卡](PLAYERS.md)。确认开赛后才会启动选手。旧版文件仍可走“整场配置”。示例选手不调用真实模型。

下面仅说明旧版独立先手接口 `arena.opening.v1`。完整比赛使用 `arena.match.v1`，两者的进程生命周期不同。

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
