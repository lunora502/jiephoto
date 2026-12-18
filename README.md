# 捷画 JieDraw

按一个全局快捷键，秒开画板，随手画，秒收起。常驻托盘、轻量、快速。
v0.3：草稿自动保存、屏幕批注层、截图进画布、置顶开关、透明导出、开机自启、安装/卸载脚本。
v0.3.3：图片粘贴进画布直接手绘（位图 / 透明 PNG / 复制的图片文件）、17 色色板 + 自定义取色。
v0.4.0：快捷几何图形（直线/箭头/矩形/椭圆，Shift 约束比例）、画布底纹切换（白底/方格/点阵/深色黑板）、图片文件拖放进画布、透明 PNG 剪贴板保真、打开保存目录、屏幕批注与截图覆盖层深度修复升级。
v0.5.0：`Ctrl+Alt+Q` 唤醒提速——按键到画板可见从约 3.4 秒降到约 0.4~0.7 秒（极简原生唤醒器 `JieDrawWake.exe` 取代 Explorer 的开始菜单快捷键热键），应用内启动链路精简，并修复"上一个实例刚退出时唤醒被吞掉"的问题。

v0.5.0 追加：**复制区域到剪贴板**——在画布上拖一个框，框内画面直接变成图片进剪贴板（工具栏「截图」旁的虚线框按钮，或 `Ctrl+Shift+C`）。

v0.5.0 追加：**图形工具升级**——工具栏第一行有了一个带名字的 **「▢ 图形 ▾」** 按钮：点左半直接用当前图形画，点 ▾ 展开全部 **9 种图形**（直线 / 箭头 / 双向箭头 / 矩形 / 圆角矩形 / 椭圆 / 三角形 / 菱形 / 五角星）。画出来的图形和手绘笔迹一样可以选中、拖动、缩放、撤销、复制。

v0.5.0 追加：**图形样式 / 文字 / 序号标记**——
- **样式**（「▢ 图形 ▾」菜单底部）：**描边 / 填充 / 虚线 / 高亮**，对 9 种图形都生效。高亮 = 无边框的半透明色块，适合在内容上划重点；填充 / 高亮只对封闭图形有意义，直线 / 箭头仍按描边画。填充、虚线、高亮画出来的是图片元素，同样可以选中、拖动、缩放、撤销、复制、存草稿、导出。
- **文字**（菜单里的「文字」）：在画布上点一下，原地出现输入框，`Enter` 落笔、`Shift+Enter` 换行、`Esc` 取消。落笔后是一张图片元素，可以拖动、缩放；字号和颜色跟随当前笔的粗细和颜色（滚轮调粗细即调字号）。
- **序号标记**（菜单里的「序号标记」）：在画布上点一下放一个带数字的圆圈，自动接着画布上已有的最大编号往下排（①②③…）；撤销或删掉某个标记后，号码自动让出。大小和颜色同样跟随当前笔。

> 填充 / 虚线 / 高亮图形、文字、序号标记落笔后都是图片元素：橡皮擦不掉，要用选择工具选中后按 `Del`，或点「清空」（有笔迹时先清笔迹，再点一下清图片）。
> 详见 [开发文档.md](./开发文档.md)

## 快捷键

| 快捷键 | 作用 |
|---|---|
| `Alt+Q`（默认，可在设置中修改或停用） | 全局 显示/隐藏 画板（应用运行中） |
| `Ctrl+Alt+Q` | **快捷键唤醒**：应用没运行时按下 → 直接启动捷画并弹出画板（主程序不必开机自启）；应用已运行（收起）时按下 → 直接唤出画板。由极简唤醒器 `JieDrawWake.exe` 接管（约 5 MB 内存、空闲 0% CPU） |
| `Esc` | 收起画板（笔迹保留） |
| `Ctrl+S` | 保存 PNG 到 `图片\JieDraw\` |
| `Ctrl+Shift+O` | 打开保存目录（有最近保存文件时自动高亮选中该文件） |
| `Ctrl+Shift+C` | **复制区域**：在画布上拖出矩形，框内画面（底纹 + 图片 + 笔迹）以图片进剪贴板，自动回到之前的工具；再按一次 / `Esc` / 右键取消。也可以点工具栏「截图」旁边的虚线框按钮。注意「截图」是去截屏幕上别的内容放进画布，要取画布自己的内容用这个 |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做（Ctrl+Shift+Z 亦可重做） |
| `Ctrl+C` / `Ctrl+V` | 复制（有选中=选中笔迹或单张图片，否则整画布，同时写入原生 PNG 流保留透明通道）/ 粘贴笔迹或**图片**（位图、透明 PNG、资源管理器里复制的图片文件；也支持直接**拖放图片文件**进画布），粘贴/拖入后直接就能在图上画 |
| `Ctrl+1/2/3/4/5/6` | 切换 笔 / 荧光笔 / 橡皮 / 框选 / 点选 / 套索 |
| `Ctrl+7/8/9/0` | 切换 **直线 / 箭头 / 矩形 / 椭圆**（拖拽实时预览；按住 `Shift` 约束——直线类吸附 45°，其余变正方：正方形 / 正圆，拖拽中 `Esc` 取消）。其余 5 种图形没有快捷键：点工具栏第一行的 **「▢ 图形 ▾」**——左半直接用当前图形画，点 ▾ 展开全部 **9 种图形**（直线 / 箭头 / 双向箭头 / 矩形 / 圆角矩形 / 椭圆 / 三角形 / 菱形 / 五角星），以及 **文字**、**序号标记** 两个工具和底部的 **样式**（描边 / 填充 / 虚线 / 高亮）。文字输入期间快捷键都归输入框（`Ctrl+Z` 撤销输入、`Esc` 取消输入，画板不会收起） |
| `F11` | 全屏 ↔ 还原（也可双击工具栏空白处或点 □ 按钮） |
| 滚轮（光标在画布上） | 循环切换粗细档位 |

托盘：**左键单击**唤起/收起画板，右键菜单（屏幕批注/打开保存目录/设置/退出）；重复双击 exe 会激活已运行的实例。**草稿每 2.5s 自动保存**（崩溃也不丢）、窗口位置/大小/全屏状态记忆。

## 构建与运行

```bash
cd src/JieDraw
dotnet build -c Release
./bin/Release/net8.0-windows/JieDraw.exe   # 启动后常驻托盘，按 Alt+Q 唤起；Ctrl+Alt+Q 唤醒由同目录的 JieDrawWake.exe 提供
```

`JieDrawWake.exe`（随包，已提交在 `src/JieDraw/Assets/`）由 `tools\build-wake.ps1` 从 `src\JieDrawWake\main.rs` 编译（纯 Win32、零依赖，需要 rustc）；没有 rustc 也能直接用已编译好的那份。

## 屏幕批注（v0.3 / v0.4 / v0.5 升级）

工具栏 ✏ 或托盘「屏幕批注」：整个屏幕变成画布，直接在屏幕上画。独立悬浮工具条支持**拖拽移动**、**穿透/绘制**一键切换、**笔 / 荧光笔 / 橡皮 / 图形 ▾**、真快照**撤销/重做（`Ctrl+Z`/`Ctrl+Y`）**、**整屏截图（`Ctrl+S`）**；`Esc` 或 ✕ 退出（工具条与画布均响应 `Esc`，防重复多开）。「图形 ▾」与主画板共用同一个 9 种图形的菜单：点「图形」直接用当前图形（默认矩形）在屏幕上拖拽，点 ▾ 换图形，按住 `Shift` 约束角度 / 比例；拖拽中按 `Esc` 只取消这一笔，再按 `Esc` 才退出。批注层里的图形按当前笔色和粗细描边。

## 设置

点工具栏 **⚙** 或托盘右键 **设置…**：

- **唤起热键**（可选）：点击输入框后直接按下新组合键即改；**清空并保存 = 停用全局热键**（之后托盘双击唤起）；新键被占用自动回滚，即时生效免重启
- **开机自动启动**（默认关）：勾选即写入注册表（HKCU `...\Run`），登录后常驻托盘
- **快捷键唤醒**（默认开，推荐）：未运行时按 `Ctrl+Alt+Q` 直接启动捷画并弹出画板。由随包的极简唤醒器 `JieDrawWake.exe` 接管该热键（约 5 MB 内存、空闲 0% CPU），**唤醒器会随登录自启**（HKCU `...\Run` 的 `JieDrawWake` 项，与主程序的「开机自动启动」相互独立）；关闭本开关即退出唤醒器并删除该自启项。应用热键若设为 `Ctrl+Alt+X` 形式，唤醒热键自动跟随为同一组合。exe 挪位自动修正
  > v0.4 及以前用 Windows 开始菜单快捷方式自带的热键实现"零后台唤醒"，实测按键到拉起进程约 3 秒；v0.5 改为唤醒器后约 0.1 秒。首次运行新版本会自动删除旧的带热键快捷方式。
- **保存目录**：浏览… 选择（留空 = `图片\JieDraw`）
- **透明背景 PNG**：导出带透明通道（部分聊天工具粘贴会显示黑底，按需开关）

也可手改 `%APPDATA%\JieDraw\settings.json`（`"Hotkey": ""` 即停用）后重启，完整字段示例：

```json
{
  "Hotkey": "Alt+Q",
  "PenColor": "#1A1A1A",
  "CustomColor": "",
  "PenSize": 4,
  "Topmost": true,
  "SaveDir": "",
  "TransparentExport": false,
  "CanvasBackground": "white",
  "UpdateUrl": "",
  "WinLeft": 133.3, "WinTop": 100.0,
  "WinWidth": 666.7, "WinHeight": 466.7,
  "WinMaximized": false
}
```

## 安装 / 分发

```powershell
# per-user 安装（免管理员）：复制到 %LOCALAPPDATA%\JieDraw + 快捷方式
powershell -ExecutionPolicy Bypass -File installer\install.ps1 -Launch
# 需要开机自启时加 -AutoStart；卸载：
powershell -ExecutionPolicy Bypass -File installer\uninstall.ps1

# 便携包：dist\JieDraw-0.3.0-portable.zip（解压即用；v0.5 起包内含 JieDrawWake.exe，与 JieDraw.exe 放在同一目录即可）
```

## 测试

```powershell
powershell -ExecutionPolicy Bypass -File test\smoke-test.ps1          # 显隐/画线管线
powershell -ExecutionPolicy Bypass -File test\uia-test.ps1           # 保存/复制（锁屏可用）
powershell -ExecutionPolicy Bypass -File test\uia-settings-test.ps1  # 设置/停用热键/✕退出
powershell -ExecutionPolicy Bypass -File test\uia-v02-test.ps1       # 全屏/荧光笔/位置记忆/自启
powershell -ExecutionPolicy Bypass -File test\uia-undo-test.ps1     # 画线→撤销→重做（需解锁）
powershell -ExecutionPolicy Bypass -File test\uia-select-paste-test.ps1  # 选择工具/复制粘贴（需解锁）
powershell -ExecutionPolicy Bypass -File test\t1-test.ps1           # 草稿持久化/Del/日志轮转/保存目录
powershell -ExecutionPolicy Bypass -File test\t2-test.ps1           # 置顶/透明导出/截图联动
powershell -ExecutionPolicy Bypass -File test\t3-test.ps1           # 屏幕批注层/安装卸载/更新检查
powershell -ExecutionPolicy Bypass -File test\t4-test.ps1           # 优化项：草稿自动存/单实例激活/滚轮/自愈/贴图
powershell -ExecutionPolicy Bypass -File test\t5-test.ps1           # 快捷键唤醒：旧版迁移/唤醒器开关/真实 Ctrl+Alt+Q 耗时（按键步骤需解锁）
powershell -ExecutionPolicy Bypass -File test\t6-paste-image-test.ps1     # 粘贴图片：多源剪贴板/分级清空/草稿恢复
powershell -ExecutionPolicy Bypass -File test\t7-color-palette-test.ps1   # 色板/自定义取色
powershell -ExecutionPolicy Bypass -File test\t8-v04-test.ps1             # v0.4.0 九步全覆盖：几何图形（含「图形 ▾」真实鼠标开关菜单、样式/文字/序号的真实鼠标键盘）/底纹/透明剪贴板/拖放/打开目录/批注与截图层（含批注层图形菜单）
powershell -ExecutionPolicy Bypass -File test\t9-copy-region-test.ps1   # 复制区域：真实拖框 + 剪贴板像素（需解锁、无人使用）
powershell -ExecutionPolicy Bypass -File test\headless-test.ps1        # 无窗口回归：复制区域、图形工具、图形样式 / 文字 / 序号标记、批注层图形，不弹窗、不占鼠标键盘、不碰剪贴板，有人在用电脑时也能跑；并把工具栏 / 图形菜单 / 九种图形 / 画布效果离屏渲染到 test-out\headless\ 供目检
powershell -ExecutionPolicy Bypass -File test\e2e-test.ps1           # 真实按键全链路（需解锁）
# 一次跑完上面全部（每套独立进程，自动备份/还原设置与草稿）——会反复弹窗并接管鼠标键盘，仅在无人使用电脑时运行：
powershell -ExecutionPolicy Bypass -File test\run-all.ps1
```
