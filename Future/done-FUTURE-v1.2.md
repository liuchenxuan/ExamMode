# 考试模式 v1.2.1 · 未来需要增加功能（已全部在 v1.3.0 完成）

> 本文为原 `Future/FUTURE-v1.2.md` 路线图。**以下 19 项已全部在 v1.3.0 中完整实现（标记 ✅，无挑选、无遗漏）。**
> 后续聚焦单机单班周测与考试看板美化的规划请见：
> - [`README.FUTURE-100.md`](../README.FUTURE-100.md)（未来需要增加的 100 个功能）
> - [`README.ROADMAP.md`](../README.ROADMAP.md)（未来多个版本的长远计划与 12 大改进大方向）

---

## 一、考试识别与排程

1. ✅ 🟡 **考试安排批量导入**：从 Excel（`.xlsx`）/ CSV 一次导入整个考试周（日期、科目、起止、考场、单双周），零第三方依赖，支持合并/覆盖与模板下载（`Services/ScheduleImporter.cs`）。
2. ✅ 🟡 **支持单双周模式**：全局单双周筛选 + 手动计划/拆分规则 `[单]`/`[双]` 标签，优先读取 ClassIsland `GetCyclePositionsByDate`，支持自定义基准日回退（`Services/ExamScanner.cs`、`Services/Parsing.cs`）。
3. ✅ 🔴 **支持课表拆分**：支持同一节周测课程拆分为多场考试（按分钟 / 百分比 / 绝对子时段 / 可选间隔），零间隔时自动无缝衔接且不关闭看板服务（`Services/ExamScanner.cs`、`Services/ExamEngine.cs`）。
4. ✅ 🟡 **事件驱动的课表联动**：订阅 `ILessonsService`、`Profile`、`ClassPlan.ClassesChanged` 与集合变更事件，50ms 去抖后毫秒级重算，取代高频轮询（`Services/ScheduleWatcher.cs`）。
5. ✅ 🟡 **考试冲突检测**：检测时间重叠、间隔过短、同一考场双排（同一拆分组无缝衔接自动豁免），在设置页横幅、自检与看板提示（`Services/ConflictDetector.cs`）。

## 二、提醒与播报

1. ✅ 🟡 **提醒规则引擎**：支持 `剩余<=25%`、`已用>=50%`、`剩余<=10m`、`进入最后一页`、`页码>=N`、`暂停恢复`、`科目=...` 及 `&&` 组合与 `[仅横幅]` 静音标签（`Services/RuleEngine.cs`）。

## 三、考场看板

1. ✅ 🟡 **考场查询与导航页**：`/lookup` 走廊触控屏页面，支持学号/姓名查询、触控数字键盘、姓名脱敏、6×6 座位高亮示意图与考场路线指引（`Web/lookup.html`、`Services/SeatDirectory.cs`）。
2. ✅ 🔴 **全校考场总览大屏**：`/overview` 教务处视图，聚合本机 + 局域网对等考场 + 外部心跳上报，汇总未开始/准备/进行中/已暂停/已结束/异常/离线状态（`Web/overview.html`、`Services/OverviewHub.cs`）。
3. ✅ 🟢 **最后音效**：最后 X 秒播放内置合成的轻微滴答 / 柔和心跳 / 混合音效（可关、独立音量、主铃声自动避让），看板同步微脉冲（`Services/BellService.cs`、`Services/ExamEngine.cs`、`Web/index.html`）。

## 四、安全与防作弊

1. ✅ 🔴 **PIN 加盐哈希存储**：所有 PIN / 确认码 / 上报口令使用 PBKDF2-HMAC-SHA256（120,000 次迭代 + 16 字节随机盐）存储，签名口令与本地密码亦加密/派生存储，旧配置 v2→v3 自动迁移（`Services/PinCrypto.cs`、`Services/SettingsStore.cs`）。

## 五、数据、统计与报告

1. ✅ 🟢 **学期报告自动生成**：到达学期结束日自动生成可视化 HTML 学期报告（含分科目、月度趋势、事件分类），并支持 SMTP 邮件发送（`Services/SemesterReportService.cs`、`Services/Reports.cs`）。
2. ✅ 🟢 **自定义事件类型与统计**：支持自定义考场事件分类，自动同步至看板与手机遥控下拉框，并在统计面板、学期报告、复盘报告与年度回顾中分别统计（`Services/Parsing.cs`、`Services/ExamJournal.cs`）。

## 六、设置与使用体验

1. ✅ 🟡 **设置变更历史与回滚**：自动保存最近 50 份配置快照，支持字段级差异对比（敏感字段自动脱敏）与管理员一键回滚（`Services/SettingsHistory.cs`、`Services/SettingsStore.cs`）。

## 七、考中管理

1. ✅ 🔴 **暂停 / 恢复计时**：新增 `ExamPhase.Paused`，突发状况一键暂停冻结倒计时与提醒，恢复后按实际暂停时长自动顺延结束时间与所有未触发提醒，并写入历史与审计（`Services/ExamEngine.cs`、`Services/PlanBuilder.cs`、`Web/index.html`、`Web/remote.html`）。

## 八、考后

1. ✅ 🟢 **考试日历导出（iCal）**：导出 RFC 5545 标准 `.ics` 日历文件（含考试安排、考场、15 分钟提醒与考试日全天事件），并提供 `/api/calendar.ics`（`Services/Reports.cs`）。
2. ✅ 🟡 **考试复盘报告**：对比计划与实际时长、暂停记录、提醒送达率、事件与更正，自动生成针对性改进建议（`Services/Reports.cs`、`/api/report/retrospective`）。
3. ✅ 🟢 **年度考试回顾**：`/annual` 可视化年度汇总页面（场次、总时长、常用科目、最佳准点率、12 月分布、事件分类），支持复制分享文案、打印 PDF 与导出独立 HTML（`Web/annual.html`、`Services/Reports.cs`）。

## 九、画面与体验优化

1. ✅ 🔴 **做多个管理页或收缩栏**：设置页重构为 **8 大管理分页 + 可折叠左侧导航栏 + 跨页即时搜索**；看板新增左侧快捷导航抽屉与可折叠右侧信息栏（快捷键 `B`）（`Views/ExamSettingsPage.cs`、`Web/index.html`）。
2. ✅ 🟡 **美化页面布局**：设置页新增顶部版本横幅、KPI 指标卡片、冲突预警横幅、柔和圆角卡片与分组折叠；看板升级毛玻璃顶栏与侧栏、分组弹出菜单、暂停态琥珀横幅、拆分连考/页码/冲突胶囊与结束总结快捷操作（`Views/ExamSettingsPage.cs`、`Web/index.html`、`Web/remote.html`）。
