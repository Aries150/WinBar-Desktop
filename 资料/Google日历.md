# 连接 Google 日历

不连接账号也可以使用本地待办。原有待办保留在本机，登录不会把它们上传到 Google。

## 首次配置

1. 在 [Google Cloud](https://console.cloud.google.com/) 选择或新建一个项目，为同一个项目启用 [Google Tasks API](https://console.cloud.google.com/apis/library/tasks.googleapis.com) 和 [Google Calendar API](https://console.cloud.google.com/apis/library/calendar-json.googleapis.com)。
2. 打开 [Google Auth Platform](https://console.cloud.google.com/auth/overview)，填写应用信息。如果外部应用处于测试阶段，在受众页面添加自己的测试账号。
3. 进入[客户端](https://console.cloud.google.com/auth/clients)，创建类型为「桌面应用」的 OAuth 客户端，下载 JSON。请将文件保存在仓库外。
4. 打开 WinBar 设置 → Google 日历 → 导入 JSON，再点「登录 Google」。在系统浏览器中选账号并授权。WinBar 通过本机回调接收登录结果。
5. 在 Google 日历中勾选「任务」。选一个日期，在 WinBar 输入待办并按回车，随后在 Google 日历对应日期确认。

## 日常使用

- 点击组件顶部的月份展开月历。选中日期后，新待办采用该日期。点「近期」返回默认视图。
- 点击组件顶部的天数可以设置今天之后再看几天。选择「仅今天」时，未指定日期的旧待办仍可在列表中找到。
- 已连接时，新待办先保存到本地，再上传到 Google Tasks 默认列表。同步期间也能连续新增。圆圈可勾选，双击文字可改名。删除云端任务需要确认。色条标记主日历的只读日程。
- 任务和日程每五分钟自动刷新。若需等待其他应用，在「自动同步」中选择一个会注册系统托盘图标的程序。它启动满 10 秒后自动同步，退出时暂停。WinBar 仅保存可执行文件名，不会代为启动程序。点「清除」恢复默认行为。右键组件可立即同步。
- 主日历只读取从今天到未来 30 天的活动。尚未加载的日期会显示提示，任务日期不受这个窗口限制。跨天定时活动在结束当天可显示结束时间。
- 同步中或离线时，已有 Google 任务的改名、改期、勾选和删除都会先加密保存到本机，界面立即显示更改。网络恢复后会重试。若本地写入失败，新增和改名的输入内容会保留，按回车重试或按 Esc 放弃。

## 同步核对与恢复

- 分别新增的待办各自上传，即使改名、改期后同日同名也会保留多条。「同步本机待办」执行旧数据迁移时，只有唯一匹配的一对同日同名未完成任务会自动关联。
- 读取云端失败时，新建待办留在本机等待重试。如果新建请求已发出但未收到确认、旧上传队列的状态不明确，或者迁移时有多个匹配项，WinBar 会保留本地副本并显示「核对」。先点「立即同步」并查看 Google Tasks。
- 若确认缺少该任务，点「核对」并选「是」单独上传。选「否」会保留本地副本并停止上传。云端已有对应任务时，可以删除多余的本地副本。选「取消」会保持待核对状态。
- 点组件顶部的「改动待同步」可查看已有任务的未同步修改和删除操作。其他设备改动了同一任务时，WinBar 会暂停该项同步。点「改动有冲突」可选择在最新云端版本上应用本机改动，或放弃本机改动。若云端已删除该任务，想保留内容可先另行新建待办。
- 本地待办保存在数据目录的 `todos.json`。写入时保留上次版本 `todos.json.bak`。主文件损坏时会尝试读取备份，下一次保存会另存损坏的原文件。若无法读取，WinBar 暂停本地写入，检查文件后可在组件上点「重试」。

## 账号和数据

WinBar 请求 Google Tasks 读写权限和本人所拥有日历的活动只读权限。客户端配置、令牌、云端缓存及已有云端任务的修改队列由当前 Windows 用户的 DPAPI 加密，保存在数据目录的 google 子目录。修改队列绑定当前登录，重启后会继续同步。未同步修改需先同步或核对并放弃，才能断开账号。断开账号会清除本机令牌和缓存，保留客户端配置，尚未上传的新建任务转为仅本机。要撤销授权，请打开 [Google 账号连接](https://myaccount.google.com/connections)。

相关文档包括 [Google 桌面 OAuth](https://developers.google.com/identity/protocols/oauth2/native-app)、[Google Tasks 日期字段](https://developers.google.com/workspace/tasks/reference/rest/v1/tasks)和 [Google 日历中的任务](https://support.google.com/calendar/answer/9901136?hl=zh-Hans)。
