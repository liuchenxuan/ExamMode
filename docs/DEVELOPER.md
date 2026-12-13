# 开发者文档：IExamModeApi

其他 ClassIsland 插件可以订阅考试模式的事件，而无需引用本插件的内部类型。

## 获取接口

```csharp
using ExamMode.Services;   // 引用 ExamMode.dll（ExcludeAssets=runtime，运行时由宿主加载）

var api = IAppHost.GetService<IExamModeApi>();
if (api.IsExamActive)
    Console.WriteLine($"当前考试：{api.Current!.Subject}");

api.ExamArmed   += (_, e) => Log($"已装载 {e.Subject}（{e.Start:HH:mm}）");
api.ExamStarted += (_, e) => Log($"开考 {e.Subject}");
api.ExamEnded   += (_, e) => Log($"结束 {e.Subject}");
api.ExamStopped += (_, e) => Log($"考试模式关闭：{e.Reason}");   // 手动终止 / 正常结束 / 课表移除 / 演练 …
```

## 事件

| 事件 | 触发时机 |
|---|---|
| `ExamArmed` | 考试被装载（考前 N 分钟，或演练 / 临时考试创建时） |
| `ExamStarted` | 到达开考时间，进入考试进行中 |
| `ExamPaused` | （v1.3）考试被暂停计时，`Reason` 为暂停原因 |
| `ExamResumed` | （v1.3）考试恢复计时，`Reason` 为自动顺延时长文本 |
| `ExamEnded` | 到达结束时间（含延时、提前结束），进入冷却期 |
| `ExamStopped` | 考试模式关闭。`Reason` 为：`正常结束` · `提前结束` · `手动终止` · `课表移除` · `演练` |

`ExamEventArgs`：`ExamId`、`Subject`、`Start`、`End`、`Reason`、`IsDemo`。

## 注意

- 事件在考试引擎线程上同步触发，订阅者的异常会被吞掉，**不会**影响考试；请勿在回调里做耗时操作。
- 手动终止时，`ExamStopped` 触发时声音已被停止。
- 免打扰期间，你的插件发出的提醒会被考试模式拦截，除非来源 ID 在白名单里（日志会提示被拦截的来源 ID）。

## 本地看板接口（仅本机，需要令牌）

`GET /api/state` · `GET /api/plan` · `GET /api/replay?i=0` · `GET /api/report?fmt=docx|html` · `GET /api/report/semester` · `GET /api/report/retrospective?i=-1` · `GET /api/history?fmt=csv|xlsx` · `GET /api/calendar.ics` · `GET /api/annual?year=2026` · `GET /api/lookup?q=...` · `GET /api/overview` · `GET /api/conflicts` · `GET /api/settings/history` · `GET /api/schedule/template?fmt=csv|xlsx`
`POST /api/control`（`stop / extend / endnow / mute / resume / pause / unpause / page / rollback / incident / ticker / correction`，需要 `X-Exam-Token`，并受多级 PIN 约束）· `POST /api/schedule/import` · `POST /api/overview/report`。
这些接口仅供插件自带看板使用，不保证稳定。

## v1.4 新增接口（仅本机，写操作需 `X-Exam-Token`，并受 PIN 约束）

| 路径 | 说明 |
|---|---|
| `GET /studio` | 可视化工作室页面 |
| `GET/POST /api/v14/config` | 看板设计配置（`V14Json`），GET 对局域网只读看板开放 |
| `GET/POST /api/planner` | 每周周测计划：`save / preview / migrate / rollback / import-preview / import-apply / from-lessons` |
| `GET /api/planner/week` · `/api/planner/csv` | 周视图数据 · CSV 导出 / 模板 |
| `GET/POST /api/studio/settings` | 设置项目录与批量修改（不含口令类字段） |
| `GET/POST /api/studio/snapshots` · `GET /api/studio/diff` | 命名快照、变更历史、差异与按项回滚 |
| `GET /api/studio/export` · `POST /api/studio/import` | 分区导出 / 导入预览与应用 |
| `GET /api/v14/stats · history · compare · review · timeline` | 统计、历史（含标签）、同科目对比、复盘卡、时间线 |
| `GET /api/v14/data/health` · `POST /api/v14/data/purge · graduate` | 数据体检、范围清理、毕业清除 |
| `GET /api/v14/preflight · capabilities · diag` | 并行自检、能力检测、脱敏诊断包 |
| `GET /api/v14/backups` · `POST /api/v14/backup · restore` | 更新前备份与恢复 |
| `POST /api/control` 新动作 | `quick · notice · noticeclear · corrEdit · corrRevoke · corrPin · away · awayEnd · adjust · setEnd · undo · incidents · cancel` |

`ExamStateDto.V14` 携带 `examId / stageTemplate / notices / correctionItems / away / delivery / undoLabel` 等扩展状态。

## 运行测试

```bash
dotnet test tests/ExamMode.Tests
```
测试项目直接编译与 ClassIsland 无关的纯逻辑源码（`WeeklyPlanner`、`Parsing`、`RuleEngine`、模型），无需宿主。
