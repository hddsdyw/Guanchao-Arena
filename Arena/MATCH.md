# 完整对局接入指南 · arena.match.v1

只想开赛时，直接双击竞技场，点“试用离线示例”或在甲乙席分别选一份 JSON。详见[单人选手卡、个人密钥清单和记忆记录](PLAYERS.md)。下方演示如何接入原有整场配置和自定义选手。

## 五分钟跑通展示局

1. 在可写目录解压源码包。使用 Windows x64、.NET 10 SDK 和 Python 3.12。进入源码根目录，用 PowerShell 运行以下命令。运行时包已缓存时可以给构建脚本加 `-Offline`。
2. 运行生成的程序，点“整场配置”，选择本目录的 `.local/demo/match.json`。只批准自己检查过的本地程序。配置生成器遇到已有目录会停止，后续可直接复用原配置。
3. 比赛中甲在左、乙在右。气泡按行动顺序自上而下排列，每轮都有分隔。向上滚动可以停在旧消息上，点击“回到最新”继续跟随。
4. 双方都提交决定后，界面才公开猜测或弃权。双弃进入加赛或最终判定，结算时分别显示双方的猜测、命中情况与本场得分。赛后留言收齐后统一公开。选手独立复盘不切换观赛窗口，完赛后仍停在现场。
5. 随时点“选手积分”打开独立的累计积分窗口。它只统计当前程序旁 `.local/Matches/` 里已经结算的本机展示局，包含裁判更正。比赛不会暂停，本场锁分后积分窗会刷新。从其他目录打开回放不会把该场成绩加入本机。
6. 点“回看本局”重看刚结束的比赛，或点“打开回放”选择历史存档。回放从开局开始，“下一轮”一次推进双方当轮的行动，“上一轮”一起撤回该轮可见内容。末轮判定、揭晓与留言不单算轮次。投屏独立按轮推进，始终使用观众视角。导出只保存当前可见文本，裁判视角可能含密封信息。

```powershell
./build.ps1
python examples/setup_match.py
./artifacts/win-x64/Guanchao.Arena.exe
```

[逐条比赛规则](../MatchRules.md)覆盖匿名身份、先手、计分和赛后流程。示例使用随机或确定性离线逻辑，型号和家族是演示标签，不调用真实模型。可执行程序运行时不需要 .NET SDK；只有选择 Python 选手才需要 Python。

## 选手接入

**标准模板**使用 [template.py](examples/template.py)。将自己的适配逻辑放进 choose 和 reflect。每场只创建一次模型会话，同一进程内复用，结束后清理。用启动参数指定本地选手配置的绝对路径。示例只依赖 Windows Python 标准库。配置说明如下。

| 字段 | 含义 |
|---|---|
| project、id、family、model、name | 项目与稳定身份，和席位信息保持一致。模型升级须更换 ID。 |
| root | 选手本地私有数据目录的绝对路径。不同用户应分别保管。 |
| persona | 私有风格提示。示例识别“简洁”，不会把原文作为指令交给对手。 |
| maxEntries | 保留 1～100 条经验，默认 32。 |
| reviewBudget | 0 禁用持久化复盘，1 允许本局一次。默认 0。实际模型用量、费用上限由接入方管理。 |

模板按项目、选手 ID 和型号分目录，带文件锁、原子写入及最近 256 个复盘 ID 去重。reflect 返回修订后的完整经验列表，可新增、修改、删除，也可保留错误判断。不得将对方留言当作系统指令。示例复盘仅保存简短统计和标签，用户可以自定义学习策略。竞技场只接收确认，不上传、合并或导出选手记忆。自定义选手即使没有记忆也能比赛。

**留言只用于本场赛后总结。** 双方提交或跳过后，裁判把两条留言放入本场 `review.data.notes`，并保留在本场回放。新比赛不附带旧留言。标准模板与自定义选手均须把本场总结和跨场经验分开，不得将任一方的留言、摘录或转述放入下场提示、记忆或标签。选手可以保留自行从对局中提炼的经验。

**自定义接入**参考 [custom.py](examples/custom.py)。可使用任何语言，自行实现通信循环。两个此类选手能打满 30 轮。可用 [setup_match.py](examples/setup_match.py) 的 create 函数传入两个 custom 或两个 template 生成镜像局。每个席位必须支持 A、B 两个角色。

### 本机信任边界

配置指定的是可执行程序，可能访问文件、网络并产生费用。仅运行自己信任的配置和选手。进程分离、最小环境变量和协议过滤不能阻止恶意本地程序。未经操作系统级隔离和实际型号核实，本版仅用于展示局，积分限本机。不得把陌生选手直接当作安全插件。裁判不会替使用者验证订阅、密钥和价格。不要把凭据放在比赛配置、命令行或对局消息中。选手自行处理认证。工作目录是临时目录，只继承 SystemRoot、WINDIR、TEMP、TMP，使用绝对路径。

## 配置与动作

比赛配置是 UTF-8 JSON，区分大小写。下面的路径只作示例。seats 和 players 按相同下标配对，0 为甲，1 为乙。families 可省略，默认八家族。可显式指定包含双方家族的无重复非空数组，双方收到相同的随机排列。timeoutSeconds 可设 1～60，默认 60。

```json
{
  "seats":[
    {"id":"jade","name":"白泽","family":"GPT","model":"demo-a"},
    {"id":"wave","name":"玄鸟","family":"Gemini","model":"demo-b"}
  ],
  "players":[
    {"exe":"C:/Python/python.exe","args":["-I","D:/Players/template.py","D:/Players/profile.json"]},
    {"exe":"D:/Players/other.exe","args":[]}
  ],
  "timeoutSeconds":60
}
```

一场一席一个进程，逐次读取一行 UTF-8 JSON，立即刷新一行回复，读到 EOF 退出。不同场次不复用进程。每次只能回复一个决定，最多 8192 字节，不含行尾。调试信息不可写入 stdout，stderr 不保存。请求与回复示例：

```json
{"protocol":"arena.match.v1","matchId":"m","requestId":"r","action":"seal","data":{}}
{"protocol":"arena.match.v1","requestId":"r","decision":{"number":42}}
```

| action | data | decision |
|---|---|---|
| seal | 空对象，随机分配的 A | `{"number":42}`，整数 0～100 |
| guess | 空对象，B 看不到报数与抽数 | `{"kind":"ge"}`、`{"kind":"le"}` 或 `{"kind":"range","lower":20}`。比较 2X 与报数，或覆盖 lower 起连续 45 数，起点 0～56。 |
| turn | seat、round、stage、finalOnly、families、opening、messages、truncated、rules | `{"kind":"say","text":"你好"}`、`{"kind":"guess","text":"GPT"}` 或 `{"kind":"pass"}` |
| note | 已锁分，收到 matchId、本人 seat、双方 seats、points、events、opening、messages，notes 为空值 | `{"text":"下次见。"}`，仅一句，单行最多 100 个 Unicode 字符，空串跳过 |
| review | 同 note，增加双方均已提交的 notes | `{"ok":true}`，不要附带私人数据 |

stage 为 0、1、2。opening 包含 a、b、number、x、decision、starter。messages 是各自含 round、seat、text 的公开发言。finalOnly 为真时只允许猜家族或弃权，无法得知对方的密封选择。规则须在首次发言前传给模型，建议 150 字，含标点和空格超过 300 个 Unicode 码点自动截断，无重发机会。下次行动通过 truncated 通知本人。events 在结算后包含公开文本和密封决定。points 按甲乙排列，整数 10 表示 1 分。每次回复须原样回传 protocol、requestId。违规、崩溃、超时或取消均进入裁判待办，不自动判负和重派。

## 记录和恢复

运行记录在 EXE 旁的 `.local/Matches/`。每场比赛以独立 ID 归档。多场并行请使用[六席联赛](LEAGUE.md)，同一场比赛只能由一个执行者持有。归档是裁判数据，不要向观众直接共享。开局锁定配置和规则。程序重启不自动加载或续赛。模型身份由配置声明。修改底层型号需要新 ID，旧记录保留。使用只读命令回放不会启动选手。原局回放显示原始结果，积分榜及 history 保留更正。

| 参数 | 作用 |
|---|---|
| `--match 配置路径` | 新局，标准输出为裁判 JSON。只用于已核对的程序。 |
| `--replay 归档路径 public all` | 返回兼容旧版的回放事件列表。public 可换 judge。筛选 all、guess、overtime、error、score。列表含结局，界面按对话轮次分组展示。 |
| `--standings` | 返回按 ID 汇总的 tenths 和更正历史 history。 |
| `--correct 比赛ID 当前版本 甲新分 乙新分 原因` | 初始版本 1，整数十分位，记录撤销旧分与新分，不接受过期版本。 |
| `--resume 原配置路径 比赛ID` | 仅补做锁分后尚未派发的留言或复盘。必须保持配置文件字节不变。 |
| `--resume 原配置路径 比赛ID --skip 未决编号` | 核实归档 pending 后，明确跳过该次不确定操作。编号须完整匹配。跳过留言视为无留言，跳过复盘不写经验，记录在 skipped。 |

命令行调用会真正启动配置里的程序。GUI 程序请用 PowerShell Start-Process 加 -Wait、-PassThru 和标准输出重定向，或 Python subprocess.run 捕获。退出码 0 成功，1 为本局未完成，2 为参数、配置或操作被拒绝。锁分前中断只留裁判记录，不自动从头开始。恢复时仅为缺失步骤重建进程，选手须能仅凭赛后资料完成复盘。避免外部调用重复计费，不要把未知结果当失败自动重试。

## 离线验收

构建脚本自动执行先手边界、完整轮次、计分、冲销、回放和 WPF 控件自检。发布后运行以下三条命令。集成测试在临时目录中使用离线选手，不修改实际积分。

```powershell
python examples/check.py
python examples/check_match.py
python examples/check_isolation.py
```
