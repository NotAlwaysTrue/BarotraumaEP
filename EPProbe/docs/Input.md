# 虚拟键鼠（`POST /input`）

点 UI、走路、按键、打字、瞄准射击的脚本语法。 连接和接口见 [Usage.md](Usage.md)。

走路、瞄准、点 UI、打字都不需要屏幕自动化。游戏窗口不在前台也行（用户在用别的窗口时照样能测）。虚拟按键同时作用于 `PlayerInput` 和 MonoGame 的 `Keyboard.GetState()`（直接读键盘的 mod，如 MoreInfo 的 ALT+N，也能收到）；鼠标只作用于 `PlayerInput`。每行一步，坐标是游戏像素（`/ui` 的 `center`，`/input` 返回的 `screen` 是画面大小）：

```
clickui 服务器列表          # 点击文字包含它的可见元素（按钮里的文字会解析到按钮）；#1 选第二个匹配，末尾加 right 用右键，hold=0.3 按住
waitui 刷新 10              # 等某个文字出现（秒）
move 1280 720 | click [left|right] [X Y] [hold=0.15] | dblclick [X Y] | scroll -3 [X Y]
                            # 连着服务器时 click/clickui/clickworld/clickitem 默认按住 0.15 秒（部分联机 UI 收不到一帧的点击）；hold=0 强制单帧
moveworld 1200 -3400 | clickworld 1200 -3400 [right] [hold=S]   # 世界坐标 -> 当前相机下的屏幕坐标
moveitem 417 | clickitem steelcabinet [right]                    # 物品：ID、identifier 或名字（离受控角色最近的）；离屏会在日志里警告
aim 1200 -3400 2 | aim item 417 | aim char crawler 1.5          # 按住瞄准键（默认右键）跟踪目标 N 秒（默认 1）
fire 1200 -3400 | fire char crawler 0.5 | fire item 417 1      # 瞄准 0.3 秒后按住射击键 N 秒（默认 0.2）；秒数只在 3 个以上参数时识别
chat 你好                   # 按聊天键（ActiveChat，默认 T）打开聊天框、输入、回车（需要在回合里）
quittomenu                  # 真人路径退出到主菜单：Esc 打开暂停菜单 -> 点"退出" -> 确认框点"是"，等到主菜单
key W 2                     # 按住 W 两秒；不带秒数 = 点一下
keys LeftShift+A 1.5        # 组合键
down left / up left / down E / up E
type 你好                   # 输入到当前获得焦点的输入框（先 clickui/click 输入框）
key Enter | key Back | key Escape
wait 0.5 | frames 3
release                     # 全部松开并关闭虚拟输入
```

键名用 `Microsoft.Xna.Framework.Input.Keys`（W、Space、Enter、Escape、LeftShift、Tab、F3、D1…）。默认键位：Select = 左键，Use = E，瞄准 = 右键，聊天 = T；`aim`/`fire`/`chat` 按游戏里实际的键位绑定按（`GameSettings.CurrentConfig.KeyMap`）。`key Escape` 会打开暂停菜单。`quittomenu` 和 `P.QuitToMenu()` 的区别：前者走暂停菜单按钮（按钮的 OnClicked 链和确认框），后者直接调 `GameMain.QuitToMainMenu`。脚本执行完才返回，结果里有每次点击命中的元素（`under mouse`）。

虚拟输入开启期间，游戏忽略用户真实的键盘鼠标，并且认为自己窗口有焦点（失焦静音也不生效）。脚本结束 120 秒后自动关闭，或用 `release` 立刻关闭。
