<p align="center">
  <img src="docs/images/logo.png" width="72" alt="WinBar logo">
</p>

<h1 align="center">WinBar</h1>

<p align="center"><a href="README.md" lang="zh-Hans">简体中文</a> · <strong>English</strong></p>

<p align="center">
  A top bar, Dock and keyboard launcher for Windows<br>
  <strong>v1.0.0</strong> · Windows 10 / 11 x64 only · MIT<br>
  <a href="https://github.com/Aries150/WinBar-Desktop/releases/download/v1.0.0/WinBar-1.0.0-win-x64.msi"><strong>Download the Windows installer (.msi)</strong></a> · <a href="https://github.com/Aries150/WinBar-Desktop/releases/tag/v1.0.0">Release notes and SHA-256</a>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#language-fonts-and-time-zones">Language</a> ·
  <a href="#live-island">Live Island</a> ·
  <a href="#launcher">Launcher</a> ·
  <a href="#desktop-and-windows">Desktop</a> ·
  <a href="#privacy-and-alerts">Privacy</a> ·
  <a href="#restore-the-windows-desktop">Recovery</a> ·
  <a href="#build-and-test">Development</a>
</p>

<p align="center">
  <img src="docs/images/island-live.gif" width="788" alt="The top bar expands as two Codex tasks finish, switches between them, then collapses">
</p>

WinBar replaces the Windows taskbar while it runs. The center of the top bar shows which Codex conversation needs a reply, how far a file transfer has progressed, or when a training run finishes. It folds away when nothing needs your attention.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: light)" srcset="docs/images/live-activities-light.png">
    <img src="docs/images/live-activities.png" width="44%" alt="Tasks waiting for a reply appear above running and completed activities">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: light)" srcset="docs/images/progress-light.png">
    <img src="docs/images/progress-dark.png" width="48%" alt="Training progress, a download and a conversation in one panel">
  </picture>
</p>

Press **Ctrl + Space** to find files, switch windows or add a task. Drag a folder onto the Dock to reach recently changed files. Choose which calendars, notifications and usage charts to keep on your desktop.

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/desktop-light.webp">
  <img src="docs/images/desktop-dark.webp" width="100%" alt="WinBar with a horizontal Dock, desktop groups on the left and tasks on the right">
</picture>

<details>
<summary>Compare the light and dark desktops</summary>

The first image follows your page theme. The image below shows the same desktop in the other theme. Select the heading again to collapse it.

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/images/desktop-dark.webp">
  <img src="docs/images/desktop-light.webp" width="100%" alt="The same WinBar desktop in the opposite color scheme">
</picture>

</details>

The previews use WinBar controls rendered with fictional data and sample windows, icons and wallpapers.

## Quick start

> [!IMPORTANT]
> **The app and installer messages use Simplified Chinese.** This guide includes the Chinese labels you'll see. Starting WinBar hides the Windows taskbar and replaces desktop icons with groups by default. To restore them, right-click a blank spot on the top bar and select **WinBar 设置 → 关于 → 退出** (Settings → About → Exit). If WinBar stops responding, use the [recovery steps](#restore-the-windows-desktop).

### Install

1. Check **Settings → System → About → System type**. Use an x64 PC running Windows 10 version 2004 (build 19041) or later, or Windows 11. Press **Win + R** and enter `winver` to check the build. There is no native ARM64, 32-bit, macOS or Linux package.
2. Download **WinBar-1.0.0-win-x64.msi** from [Releases](https://github.com/Aries150/WinBar-Desktop/releases/tag/v1.0.0) under **Assets**. The source archives are for developers. The MSI includes the .NET 10 desktop runtime. No account, SDK, Python or extra file manager is required.
3. Double-click the MSI and confirm the Windows prompts. It installs for your user account in `%LOCALAPPDATA%\Programs\WinBar`. Your desktop stays unchanged until you start the app.
4. Search the Start menu for **WinBar**. Open **WinBar 设置** to launch with Settings visible. Start at sign-in is off by default.

### Language, fonts and time zones

| What you want | What to look for |
| --- | --- |
| Open Settings | **WinBar 设置** |
| Change start at sign-in | **通用 → 开机自启动** |
| Move the Dock to the bottom | **Dock 与顶栏 → 下边** |
| Adjust privacy controls | **隐私与提醒** |
| Open your data folder | **关于 → 设置和数据 → 打开** |
| Quit and restore the desktop | **关于 → 退出** |
| Uninstall from Start | **卸载 WinBar** |

- **Language.** The switch at the top changes this guide. WinBar v1.0.0 has no English UI setting. You can copy Chinese launcher commands from this page without a Chinese keyboard.
- **Fonts.** PingFang SC is optional. WinBar also tries Microsoft YaHei UI and Segoe UI. If Chinese labels appear as squares, add Simplified Chinese language support using [Microsoft's font guide](https://learn.microsoft.com/windows/deployment/windows-missing-fonts) and restart WinBar.
- **Time zones.** The clock and timed calendar events use Windows local time. After changing time zones or setting clocks back, quit and reopen WinBar, then refresh Google Calendar online. Cached events may still show the old local time while offline. A task's due date stays on the same calendar day.
- **Regional formats.** On systems using a non-Gregorian calendar, date labels can disagree with the calendar grid in v1.0.0. Check the original calendar before relying on a date.

### Try it

1. Move the pointer to the top center for the bar or to the right edge for the Dock. Use the pin to keep either visible.
2. To match the screenshots, move the Dock from the right edge to the bottom under **Dock 与顶栏**. WinBar restarts once.
3. Press **Ctrl + Space**, type `=12*3.5` and press Enter to copy `42`.

<details>
<summary>Keep tasks and notifications without desktop shortcuts</summary>

Right-click each group title and select **在桌面上隐藏此分组（启动台里保留）**. You can still open the items from the launcher. Click the month on the task widget to expand its calendar.

![A minimal desktop with a vertical Dock and a collapsible calendar](docs/images/minimal.webp)

To hide the widgets as well, turn off **桌面文件夹** under **桌面**. The top bar, Dock and launcher stay available.

</details>

### Update, uninstall or move to another PC

- **Update.** Finish syncing, quit WinBar and wait for the taskbar to return. Back up the [data folder](#data-and-recovery), then run the new MSI. If you copied an older build into the install folder manually, move its program files out first and keep `data`. Only one instance can run per session.
- **Uninstall.** Quit the app and select **卸载 WinBar** from Start, or choose WinBar under Windows **Settings → Apps → Installed apps** (Apps & features on Windows 10). The uninstaller removes managed files and shortcuts and tries to remove this copy's sign-in task. It keeps `%LOCALAPPDATA%\Programs\WinBar\data`. Delete that folder manually only if you've verified your backups and no longer need the data.
- **Move.** Install again on the new PC. Reselect pinned apps, wallpapers and watched folders if their paths changed. Authorize Google again with the new Windows account. Keep your data folder and logs private.

### Troubleshooting

| Symptom | What to try |
| --- | --- |
| Windows warns about an unknown publisher | v1.0.0 is unsigned. Run the command below in your Downloads folder and compare the result with the release page. Stop if the source or hash is wrong or your organization blocks the install. Keep Windows protection on. |
| No window after installation | Open **WinBar 设置** from Start. Exit any other running copy before starting this one. |
| Missing runtime or DLL | Keep the installed files together. Quit WinBar and repair or reinstall using the original MSI. |
| Uninstall fails | [Restore the desktop](#restore-the-windows-desktop) and try again. Repair damaged files with the original installer. As a last resort, after disabling sign-in startup and quitting, run `msiexec.exe /x WinBar-1.0.0-win-x64.msi WINBARSKIPCLEANUP=1` from the download folder. This skips shutdown and task cleanup. Check Task Scheduler for a leftover WinBar task pointing at this installation. |
| Startup switch is unavailable | Use the installed copy. Check that Task Scheduler is available and another task hasn't claimed the same name. |
| Some features are unavailable | Drive-wide search uses Everything. Video wallpaper needs Windows media components and compatible codecs. Google sync requires separate setup. |

```powershell
Get-FileHash .\WinBar-1.0.0-win-x64.msi -Algorithm SHA256
```

## Live Island

Choose which activities to show under **Settings → Dock & top bar → Live Island** (设置 → Dock 与顶栏 → 灵动岛). To keep progress visible when the top bar hides, enable **顶栏收起后仍显示**. To try it out, copy a file large enough for File Explorer to show a progress window.

| To… | Do this |
| --- | --- |
| See all active tasks | Click the pill in the center of the top bar. Hover for full titles. Click a conversation to return to Codex or a training run to open its log folder. |
| Switch tasks temporarily | Scroll over the pill. Automatic ordering resumes after 8 seconds. Pinning and muting apply only to the current activity. |
| Find finished or failed tasks | Right-click the pill, or press **Ctrl + Space** and enter `>任务中心` to open the task center. Use `>训练` for training or `>下载` for downloads. |
| Track your own training runs | Choose a log folder under **模型训练** or use the [Python reporting helper](docs/training.md) (guide in Chinese). A progress bar appears when the total is known. |
| Share your screen | Enter `>开启演示保护` in the launcher to hide activity titles, notifications, and clipboard previews. |

Requests for a reply, failures, and recent completions take priority. Among running tasks, training comes first, followed by downloads and file operations, then Codex conversations. Paused or inactive tasks move to the back.

The task center groups activities by source. It keeps the last 40 completions and exceptions in memory. Locking Windows, turning on presentation privacy, disabling Live Island, or quitting WinBar clears this history.

<p align="center">
  <img src="docs/images/island-apps.png" width="44%" alt="Codex activity alongside downloads from IDM, Baidu Netdisk, Chrome, and Edge">
  <img src="docs/images/island-storage.png" width="48%" alt="Free space on a newly connected drive and a file copy at 63%">
</p>

<details>
<summary>Codex conversations, reply prompts, and notification permissions</summary>

- **Conversations.** WinBar reads conversation names from `session_index.jsonl` and task, question, and reply events from `sessions` under `CODEX_HOME` or the default `.codex` folder in your user profile. Each conversation has its own entry, with a short ID for an untitled one. Only an explicit completion event triggers **已完成** (completed). Interruptions appear separately. WinBar skips old alerts at startup. It makes no API calls for this feature and leaves conversation text, answers, and commands out of alerts. Titles can still reveal private information, so turn on presentation privacy before sharing your screen.
- **Reply prompts.** WinBar matches replies to question IDs. With notification access enabled, a Codex prompt in Windows notifications can briefly trigger **请查看** (please check) if it matches exactly one conversation and the log has yet to update. After a long gap, WinBar shows **等待更新** (waiting for an update). Missing local logs, index entries, or events can delay or prevent status updates.
- **Windows banners.** To keep alerts in Live Island, go to Windows **Settings → System → Notifications → ChatGPT** (or **Codex**). Turn off banners and leave Notification Center enabled. If both clients use the same app ID, the switch applies to both. You can turn banners back on in the same place.

</details>

<details>
<summary>Downloads, file operations, and removable drives</summary>

- **Downloads.** WinBar first uses window progress from Chrome, Edge, Internet Download Manager (IDM), and Baidu Netdisk. For IDM and Baidu Netdisk, it also looks for an explicit percentage in the download window title. It watches the Windows Downloads folder, the download locations in the default Chrome and Edge profiles, IDM segment folders, and common Baidu Netdisk locations. You can add up to eight local folders. Only dedicated IDM and Baidu Netdisk folders include subfolders.
- **Baidu Netdisk.** For another save location, add the actual folder under **WinBar 设置 → Dock 与顶栏 → 额外下载目录** (additional download folders). WinBar recognizes the newer `.baiduyun.p.downloading` temporary files. A new download briefly appears over a running conversation. Reply requests and completion alerts still take precedence.
- **Detection limits.** Folder monitoring observes changes and renames to temporary files without reading the downloaded content. Temporary files alone provide no percentage, and a shared folder may appear as **浏览器** (browser). A download completes when the app reports 100% or WinBar confirms the final file exists after a rename. Deleting a temporary file, canceling, or closing a window does not count. A download may go undetected if the app reports no progress and saves outside monitored folders.
- **File operations.** For copies, moves, and similar Windows operations, WinBar uses window progress or a percentage from the progress window title. It hides file names and paths. Quick operations that never open a progress window may go undetected.
- **Drives.** Connecting a local drive shows its letter and free space. If it is the only activity, click the pill to open the drive in OneCommander or Windows File Explorer. Otherwise, expand the list and click the drive letter. The entry stays visible while you hover over the pill or keep details open. WinBar reports failures to open a drive and briefly signals removal. It checks local drive letters at startup and on device changes, skipping alerts for drives already present at startup. Watched download folders reconnect automatically without scanning the whole USB drive. You can disable file operations and drive alerts separately under **Dock 与顶栏**.

</details>

<details>
<summary>Training logs, time estimates, and completion signals</summary>

- **Log folders.** Choose up to four non-overlapping local folders under **模型训练** (model training). Click an activity to open its folder or locate its log in the task center. WinBar watches new writes to `run.json`, `.log`, and `.out` files in these folders and their subfolders. It skips historical runs at startup. Enable **重启后恢复** (resume after restart) to revisit saved activity files from the last six hours. Turning this off removes the index.
- **Updates.** WinBar reads new content only, up to the last 64 KiB per read. It rechecks known active logs in case Windows combines file change notifications. With recent counts and visible progress, it refreshes about twice a second. Rechecks slow down or stop after long gaps.
- **Progress.** Logs can report `Epoch 3/8`. More precise entries such as `Epoch 3/8 Step 40/100`, `train 1400/2000`, and `val 200/360` fill the background of the pill and list row to show progress through the current epoch or stage. The Python helper can also report current and total steps. The fill resets at the next epoch or stage and turns green on confirmed completion. Without a total, WinBar displays only known values.
- **Estimates.** Loss and AP changes compare the two latest distinct observations. WinBar estimates the remaining time for the current stage after two consecutive valid epoch intervals in that stage.
- **Direct reporting.** The optional [Python helper and protocol](docs/training.md) use only the standard library. Report directly from Python or register the process ID of an existing run. A process ID alone cannot reveal loss or epoch counts.
- **Completion.** Reaching the final epoch or finishing an intermediate stage keeps the run active. Only an explicit end record marks it complete. Interruptions and failures have separate alerts. After 15 minutes without progress, WinBar shows **等待更新**. It may miss console-only output, logs outside watched folders, or unfamiliar formats. WinBar never starts training or reads model weights. Raw commands and exception text stay off the top bar.

</details>

<p align="center">
  <img src="docs/images/progress-list.png" width="392" alt="Epochs, steps, and loss for two sample runs">
  <img src="docs/images/island-accessories.png" width="392" alt="Sample Bose QC, DualSense, and Xbox connection status with battery levels where available">
</p>

- **Headphones and controllers.** WinBar briefly shows connection changes for Bose QC, DualSense, and Xbox controllers. It combines reports for the same model from Bluetooth and game controller interfaces. If a device provides no valid battery reading, only its connection status appears. WinBar does not read controller button presses. Devices already connected at startup produce no alerts.
- **Power.** Plugging in triggers one green pulse, subject to Windows animation preferences. A plug icon means connected to power without charging. A lightning bolt means charging. Unplugging and reaching full charge also trigger brief alerts.

<p align="center">
  <img src="docs/images/island-charging.gif" width="360" alt="Looping preview of the charging animation, which plays once when you plug in">
</p>

## Launcher

Press <kbd>Ctrl</kbd> + <kbd>Space</kbd> to open the launcher. Type `>` to list commands. Press <kbd>Esc</kbd> once to clear the input and again to close the launcher.

![The launcher lists settings, Bluetooth, clipboard, desktop groups, presentation privacy, and diagnostics after you type the greater-than sign](docs/images/launcher.png)

The built-in commands use Chinese labels. You can paste the examples below. Use your own paths and window titles.

| Action | Example | What Enter does |
| --- | --- | --- |
| Review recent tasks | `>任务中心`, `>训练`, `>下载` | Opens all activities and history, training, or downloads |
| Check Codex usage | `>额度` | Shows local weekly and five-hour balances and daily token counts |
| Save power temporarily | `>节能` | Toggles energy saving for this session |
| Pause alerts | `>专注` | Toggles the same Do Not Disturb switch as in WinBar settings |
| Clear the usage index | `>清理缓存` | After confirmation, removes the local quota index and keeps the original sessions |
| Open Bluetooth | `>ly` | Opens the Bluetooth panel using the pinyin initials of 蓝牙 |
| Open a folder | `>D:\Photos\Lake` | Opens the folder |
| Locate a file | `>D:\Photos\Lake\poster.png` | Selects the file in your file manager without running it |
| Switch windows | `@Notepad` | Switches to a window the Dock recognizes by title or app name |
| Calculate a print cost | `=(12+3)*4` | Copies the preview result, `60` |
| Add a local task | `+明天 Design the photo exhibition poster` | Saves the task for tomorrow. It stays local even when signed in to Google. |

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="docs/images/add-task-still.png">
  <img src="docs/images/add-task.png" width="100%" alt="Press Ctrl + Space, enter +明天 制作摄影展海报, and press Enter to add a task for tomorrow">
</picture>

For tasks, use `今天` (today), `明天` (tomorrow), or `后天` (the day after tomorrow). Omit the date to schedule the task for today.

Under **Settings → General → Launcher folder shortcuts** (设置 → 通用 → 启动台快捷目录), enter a name and choose a local folder. For example, name a folder `Photos` and type `>Photos` to open it. You can add up to 32 shortcuts. Presentation privacy hides them. These shortcuts only open folders and cannot run scripts.

### File search

Type a name or pinyin initials to search apps and items in groups. For drive-wide search, run **Everything**.

| Query | Results |
| --- | --- |
| `poster` | Matching apps, group items, and any available drive-wide results |
| `D: poster --doc` | Documents on drive D with matching names, including PDFs, Word files, and presentations |
| `Lake --fold` | Matching folders only |

Use the arrow keys or <kbd>Tab</kbd> to select a result. Press <kbd>Enter</kbd> to open it, **Ctrl + Enter** to reveal its location, or **Ctrl + Shift + C** to copy its path. Wait for the results to appear before pressing Enter.

<details>
<summary>Everything, OneCommander, and paths</summary>

- WinBar connects to a running instance of Everything. It also looks for `Everything/Everything.exe` under Program Files and Program Files (x86). If installed elsewhere, start Everything manually.
- WinBar prefers OneCommander for opening folders and locating files if its context menu entry is registered. Otherwise, it uses Windows File Explorer.
- After `>`, you can paste a full drive path in double quotes. Try `>文档文件夹` (Documents), `>桌面文件夹` (Desktop), or `>用户目录` (your user profile).

</details>

## Desktop and windows

<p align="center">
  <img src="docs/images/controls.png" width="48%" alt="Control Center with network, Bluetooth, brightness, sound and clipboard controls">
  <img src="docs/images/agenda.png" width="48%" alt="Weekly tasks and desktop notifications in light mode">
</p>

### Top bar and Dock

![The top bar with a pending conversation, Wi-Fi and Bluetooth](docs/images/live-bar.png)

| Control | How it works |
| --- | --- |
| Running app | Hover for about 0.36 seconds for window previews. Click to switch or middle-click a preview to close that window. Scroll over an app to cycle through its windows. Previews show four windows per page and fall back to titles and icons. |
| Folder stack | Drag a folder onto the Dock or pick it in **Dock 与顶栏**. Click to see up to 12 recent items, right-click to unpin. WinBar checks one level on demand and sorts the first 512 visible entries. Select **打开文件夹** to see everything. Pinning leaves files in place. |
| Wi-Fi beside Bluetooth | Connect with a saved Windows profile. For passwords, hidden networks or location permission issues, choose **系统网络列表** to open Windows networking. |
| Status strip above tasks | Click the time for the calendar and notifications, CPU or memory for Task Manager, or network speed for 30-second graphs, adapter rates and TCP connection counts. Choose **资源监视器** for per-process speeds. Collapsing tasks pauses network sampling. |
| Volume and Control Center | Click the speaker or the number to open the slider and mute button. Click again or outside to close. Scroll on the icon to change volume. Control Center also has brightness, microphone, app volume, Bluetooth and clipboard controls. |

<p align="center">
  <img src="docs/images/wifi.png" width="32%" alt="Wi-Fi networks">
  <img src="docs/images/network.png" width="34%" alt="Adapter speed and connections by app">
  <img src="docs/images/clipboard.png" width="32%" alt="Text and images in clipboard history">
</p>

### Tasks, calendar and notifications

Click the arrow beside **待办** (Tasks) or the date to open the month view. Pick a day, type a task and press Enter. Drag the date to move the card or double-click to collapse it. Click a circle to complete a task and double-click its title to rename it.

Tasks work offline. After you connect Google, new tasks entered in the widget sync to Google Tasks. The primary calendar is read-only. To connect, enable the Tasks and Calendar APIs in the same Google Cloud project, create a desktop OAuth client, then use **Google 日历 → 导入 JSON → 登录 Google**. Keep the downloaded credentials outside the repository. See the [Google setup guide in Chinese](资料/Google日历.md).

<p align="center">
  <img src="docs/images/agenda-status.png" width="344" alt="Local date, time and system status above tasks">
</p>

Windows notification access is optional. Grant access to show notifications, or revoke it to stop loading them. Enable **按应用折叠通知** to expand or collapse notifications by app.

### Codex quota and daily tokens

Expand **通知** (Notifications). The large number and blue line show **weekly quota remaining**. The scale runs from 100% at the top to 0% at the bottom. Switch between 24 hours and 7 days and hover to inspect the closest observation. Right-click the panel and uncheck **显示 Codex 额度** to hide the chart.

<p align="center">
  <img src="docs/images/quota-week.png" width="46%" alt="Weekly quota with two reset markers">
  <img src="docs/images/quota-day.png" width="46%" alt="Hover to compare a recorded value with the current balance">
  <img src="docs/images/tokens-daily.png" width="46%" alt="Token use over seven calendar days">
  <img src="docs/images/tokens-month.png" width="46%" alt="Thirty-day heatmap with missing days in gray">
</p>

<details>
<summary>Refresh, resets, usage calculations and local indexing</summary>

- **Freshness.** The updated time belongs to the local record. Records older than 15 minutes are marked stale. Reset times use local time. After a reset the balance stays blank until a new record arrives.
- **Refresh.** Click the circular arrow. A check mark and a brief green dot indicate success. The time stays unchanged if nothing new arrives. An exclamation mark indicates an incomplete read.
- **Chart.** The horizontal axis shows elapsed time. Gray dashed lines bridge sampling gaps across cycles. Hover over a marker or line to compare balances and inspect the scheduled reset.
- **Reset markers.** A new cycle places a scheduled reset at its expected time. A later deadline and higher balance before the scheduled reset indicate an early recovery, marked at the first new reading. If the deadline is unchanged or missing, an increase of at least 10 percentage points is marked as a recovery. The data cannot explain the cause or exact time between samples.
- **Daily totals.** Select 7 days for bars or 30 days for a heatmap. Both include today in local time. Each row covers 10 days. Gray means no record. Hover for input, output and totals. Click to keep a date selected, then click again or select today to reset.
- **Counting.** Local and archived sessions contribute `token_usage_record` events, deduplicated by response ID. Input includes cached tokens and output includes reasoning. Deleted records and other devices are missing. These counts cannot be converted directly to billing or usage limits.
- **Local reads.** WinBar starts at the ends of recent session files and fills seven days in the background. Opening the token view adds `archived_sessions`. Selecting 30 days expands the search. Checks run about once a minute while visible and pause when collapsed, hidden, locked or in presentation mode. The default index lives in memory. The feature saves no chats, reads no API keys and makes no API calls.
- **Estimates.** A wide card can show the five-hour balance when a 300-minute window is present. Hover over the weekly balance for the countdown. An early exhaustion estimate requires recent samples spanning at least two hours of one cycle and a drop of at least two percentage points.
- **Projects.** Under **任务中心 → 额度 → 按项目统计**, the last seven local days are grouped by the final folder name of each session's initial working directory. Matching names merge, missing names appear as unknown and WinBar never opens these paths.
- **Persistence.** Enable faster restarts in **隐私与提醒 → Codex 统计**. Modified files are reindexed. Disabling the option deletes the index. Clearing it while enabled allows it to rebuild.

</details>

### Desktop groups

On first launch, visible items from your personal and public desktops go into the inbox group. Select **+** by the launcher tabs to create a group. Right-click a tab to rename or reorder it. Drag a group header to move it, double-click to collapse and drag an edge to resize. Lock positions or save a snapshot under **桌面**.

| Action | Gesture |
| --- | --- |
| Select items | Drag on empty space in a group, Shift-click a range or press Ctrl + A for the group |
| Move across groups | Ctrl-click items, release Ctrl and drag any selected item or use the context menu. Esc clears selection. |
| Copy or cut | Ctrl + C or Ctrl + X. Ctrl + Shift + C copies paths. |
| Undo or redo a layout | Ctrl + Z or Ctrl + Y on the desktop or in the launcher with an empty search field |
| Restore hidden groups | **桌面 → 已隐藏 → 恢复显示** |

> [!WARNING]
> Delete or dragging to the Recycle Bin moves real files and folders from your personal and public desktops to the Windows Recycle Bin. For shortcuts, only the shortcut goes there. Items from other locations leave the group. **Layout undo and snapshots cannot restore deleted files.**

<details>
<summary>Deletion, layout history and snapshots</summary>

- Including This PC or the Recycle Bin disables deletion for the whole selection. Permanent deletion requires a single desktop item, Shift + Delete or the context menu, and confirmation.
- Layout history holds the last 20 steps of this session and resets when the set of items changes. It cannot undo file deletion, pasting or renaming.
- Snapshots under `layouts` contain group and path information only. Restore applies to items still present. New items go into the inbox. Automatic sorting orders them by type and name.

</details>

### Wallpaper and games

- Click the wallpaper button for the next wallpaper or right-click to choose and import files. WinBar stores videos and PNG, JPEG or BMP images under `wallpapers`, numbering duplicate names. Enable rotation by file name if desired.
- Double-click empty desktop space to pause or resume video. Under **动态壁纸**, you can pause on battery power or when a window covers the desktop.
- **通用** controls the volume and brightness overlay. It lets clicks pass through and works even while game shortcuts are suspended. Exclusive full-screen games may hide overlays. Brightness reporting depends on the monitor.
- Game detection pauses WinBar shortcuts by default. Tap the Windows key to reveal the bar and Dock. Click or right-click the controller icon for game settings, then click again to close. **暂停 WinBar 快捷键** keeps shortcuts paused after the game. Elevated games may still open Start when you tap the Windows key.

## Privacy and alerts

Before screen sharing, paste `>开启演示保护` into the launcher and press Enter. This hides tasks, notifications, previews, Live Island, app connection lists and clipboard previews. WinBar also pauses search history, clipboard capture and its own alerts. Use `>关闭演示保护` to end presentation mode.

**Check your screen before sharing.** File names in groups, Dock icons, other windows and Windows notifications can remain visible. Share just one window when possible.

Under **隐私与提醒** you can also control these features individually.

- **Clipboard.** Click to copy again or right-click to remove. WinBar keeps up to 25 text entries (500,000 characters total) and six images (48 MiB of pixels including thumbnails) in memory until exit. Oversized images are skipped and older items of the same type expire first. Pause recording, disable image history or clear on lock. Windows manages its own history separately.
- **Search memory.** Pause recording and personalized ranking, clear records or exclude a folder. Exclusion removes related history while keeping files searchable.
- **Do Not Disturb.** Silence task and sync reminders and the floating island when the bar hides. By default, this follows game shortcut suspension.

<details>
<summary>Privacy and notification settings</summary>

![Presentation privacy, notification groups, clipboard history and search history](docs/images/privacy.png)

</details>

## Data and recovery

Open **设置 → 关于 → 设置和数据 → 打开** to see the active data folder. The About page also shows the version, logs, Google sync, shortcuts and Everything status.

| Where WinBar runs | Data folder |
| --- | --- |
| Installed under `%LOCALAPPDATA%\Programs\WinBar` | `%LOCALAPPDATA%\Programs\WinBar\data` |
| Another folder while the installation directory exists | `data` next to that executable |
| No installation directory exists | `%APPDATA%\WinBar` |

<details>
<summary>Backups and read-only settings</summary>

- Back up `config.json` and `todos.json`. Their last readable copies have a `.bak` suffix. Look for `config.before-repair.*.json` if duplicate paths were repaired.
- Optional `quota-index-v1.json` and `training-*.json` files can contain counts, timestamps, read offsets, hashes or relative paths. Both indexes are off by default and stored as plain text when enabled.
- Search terms, paths and group names may appear in `search-memory.json` and `layouts`. Review logs and attachments before filing an issue. Keep the data directory private.
- Windows DPAPI protects Google tokens, calendar caches and pending edits for the current Windows user. Sync and check your tasks before downgrading. Older builds may not understand a newer queue.
- If the configuration is locked or edited elsewhere, WinBar pauses writes. Resolve the conflict and select **诊断 → 重启重读**. If tasks were changed externally, deleted or became unreadable, use **重新读取** in the task widget. Failed layout undo or restore leaves the prior layout in place.
- For a missing or damaged configuration, choose **恢复备份** under diagnostics. WinBar saves the damaged file separately. If neither copy loads, quit, save the files elsewhere and restore your own backup.

</details>

### Restore the Windows desktop

**If the app responds**, choose **WinBar 设置 → 关于 → 退出**. If desktop groups fail to attach, WinBar restores native icons. Retry under **诊断** (Diagnostics).

**If the taskbar is inaccessible**, press **Ctrl + Shift + Esc** for Task Manager. Choose **Run new task** and paste the following command. Adjust the path for a manual build.

```text
"%LOCALAPPDATA%\Programs\WinBar\WinBar.exe" --restore
```

The watchdog usually responds within five seconds. The command requests desktop recovery without forcing the app to close. WinBar exits when it responds again. The watchdog also tries to restore the desktop after about 30 seconds without a response. If both processes have exited but the taskbar is missing, restart Windows Explorer in Task Manager.

**For startup troubleshooting**, quit WinBar first. In PowerShell, run the following from its program folder. Safe mode opens diagnostics and skips wallpaper and desktop widgets. It still takes over the taskbar. Start normally next time to restore these features.

```powershell
.\WinBar.exe --safe
```

## Build and test

Install the .NET 10 SDK and Windows Desktop Runtime on Windows x64. From the repository root, build the WPF app and open Settings. If WinBar is already running, `--settings` opens the existing instance.

```powershell
dotnet build .\WinBar.csproj -c Release
& .\bin\Release\net10.0-windows10.0.19041.0\WinBar.exe --settings
```

Start at sign-in requires the installed copy. To build an MSI and SHA-256 file in `bin\packages`, use PowerShell 7 and WiX CLI 5.0.2. Keep development files and personal data out of distributions.

```powershell
dotnet tool install wix --version 5.0.2 --tool-path .\bin\wix
.\tools\Build-Release.ps1 -Wix .\bin\wix\wix.exe
```

Check the installed copy's UI resources and SQLite without taking over the desktop. Exit code 0 means success.

```powershell
(Start-Process "$env:LOCALAPPDATA\Programs\WinBar\WinBar.exe" -ArgumentList '--check-install' -WindowStyle Hidden -Wait -PassThru).ExitCode
```

Run the [test script](tools/Test-WinBar.ps1) from PowerShell 7.

```powershell
.\tools\Test-WinBar.ps1
```

The default suite uses a temporary data folder and simulated devices, network data and session logs. It leaves the desktop and system clipboard alone. It covers the shell, watchdog, calendar, search, controls, quotas, upgrades, activities, devices, network and layout. Window previews need a Windows desktop session with DWM. A failure returns a nonzero exit code.

<details>
<summary>Manual builds and optional checks</summary>

```powershell
dotnet build .\tests\WinBar.Tests.csproj -c Release
if ($LASTEXITCODE -eq 0) {
    dotnet .\tests\bin\Release\net10.0-windows10.0.19041.0\WinBar.Tests.dll
}
```

The script passes optional modes to child processes only.

| Option | What it checks |
| --- | --- |
| `-NoRestore` | Reuse restored packages |
| `-Everything` | Search filters, fast query changes and latency against running Everything without opening results |
| `-Activities` | Read-only summaries of adapters, connections, Codex events and download locations |
| `-Hardware` | Power, accessory detection and device monitoring without pairing or reading controller input |
| `-TransferSeconds 45` | Observe downloads for 1–120 seconds. Add `-TransferFolder 'D:\Example\Downloads'` for a temporary local folder. Reports source, status and counts without reading file content. |
| `-TransferSeconds 30 -ExplorerTransfers` | Observe existing Explorer progress windows and island rendering without starting copies |
| `-FrameChecks` | Generate silent test video with FFmpeg and libx264 to check orientation and seeking with software and D3D11 decoding. Requires supported hardware. |
| `-SilentVideo 'D:\Example\video.mp4'` | Three pause and resume cycles in a hidden window |
| `-SilentVideo 'D:\Example\video.mp4' -Stress` | Twenty cycles with brief occlusion and interrupted frame capture. Use a silent clip over 30 seconds long. |

For direct runs, set `WINBAR_TEST_IPC=1` in the test process or supply an absolute silent video path in `WINBAR_TEST_CYCLE` with optional `WINBAR_TEST_STRESS=1`.

</details>

<details>
<summary>Performance diagnostics and manual regression checks</summary>

- Enter `>性能诊断` for CPU, working set, private commit, icon cache, desktop and wallpaper state. The top bar, Dock, launcher and pointer views cover the last minute. Island timing includes background reads. Pointer polling can drop from 40 ms to 80 ms when idle and away from the edges with power saving enabled and the typing cat off.
- The launcher measures time to local and drive-wide results separately, including waiting and sorting.
- Manual video pause releases the player after trying to save the current frame in memory. Long occlusion can release it after 45 seconds. A covered desktop can start with a still frame. Recovery tries D3D11 first, then software decoding.
- Check Dock previews, Bluetooth, Wi-Fi, notification access and sign-in startup after updates. Use sample tasks for sync conflicts. Compare performance with the same window count, display layout and power state across idle, search, full-screen games and battery operation.

</details>

## License and credits

WinBar uses the [MIT License](LICENSE). Early window tab interactions drew on [WindowTabs](https://github.com/leafOfTree/WindowTabs). Its [license notice](licenses/WindowTabs-LICENSE.txt) is included. Third-party packages retain their licenses. See [dependencies](WinBar.csproj) and [notices](licenses/Dependencies.txt).
