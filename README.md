# 考试模式（ClassIsland 2.X）

基于官方 PluginTemplate2 / ClassIsland.PluginSdk 2.0.4 的考试模式插件。

## 功能

- 读取当天课表，按科目关键词识别周测；考前 5 分钟自动启用，考前 2 分钟重新读取课表。
- 使用 IExactTimeService，与 ClassIsland 的 NTP 与时间偏移设置共用时间源。
- 本地网页精确到秒，显示连续百分比、考试进度、科目、运行日志；首次打开要求确认科目。
- 注册考试模式提醒提供方与考前、开考、考试中、结束四个渠道。
- 考前和考试中支持任意多轮时间点与自定义文案；开考、结束铃声播放完毕后才发送提示。
- 高优先级提醒消费者屏蔽其他 ClassIsland 提醒，本插件提醒通过上下文旁路放行。
- 考试结束 10 分钟后自动退出模式并停止本地服务。
- Edge 应用窗口自动全屏；其他浏览器可点击“全屏”或按 F。

## 构建

使用教学页导出的 `New-ExamMode.ps1` 最方便。也可以在 PowerShell 中：

```powershell
dotnet new install ClassIsland.PluginTemplate.Packaging
dotnet build -c Release
```

## 配置与隐私

设置保存在 ClassIsland 为插件分配的 `PluginConfigFolder/Settings.json`。网页只监听 127.0.0.1，不上传课表或设置。提醒内容模板支持 `{subject}`、`{minutes}`、`{seconds}`、`{start}`、`{end}`。

## 验证

设置页点击“90 秒全链路演练”：12 秒后开考，72 秒时结束，30 秒冷却后自动关闭；考前、开考、考试中、结束提醒均走正式队列与铃声顺序逻辑。

## 浏览器限制

浏览器禁止无用户手势的全屏与关闭普通标签页。插件用 Edge `--app --start-fullscreen` 实现自动全屏，并跟踪专用窗口请求关闭；若系统默认浏览器仍拒绝 `window.close()`，网页会明确显示“考试模式已关闭”，插件本体、免打扰与本地服务仍会准时关闭，不会伪装成功。
