# 🎮 复拍命令

锁定碎空星，航线净空，船头偏约 134 度，巡航尚未启动。

开录先用 act.py see 看冻结首帧。命令行省略本机的截图保存路径。录像按游戏原声时钟去掉冻结等待。

| 编号 | 片内时间（秒） | 命令 |
| --- | --- | --- |
| 01 | 开录首帧 | `act.py see --take qa-four-04-900973603` |
| 02 | 0.000–0.450 | `act.py pilot --take qa-four-04-900973603 autopilot` |
| 03 | 0.450–2.767 | `act.py dwell --take qa-four-04-900973603 --sec 2.2 --no-motion` |

日志中的 pause 以 48 kHz 原声采样数和 60 fps 帧号标边界。samples 来自现场测量，game_elapsed_s 从首个放行时刻计，poll_elapsed_s 从该条命令首次读取航线开始计。原始回执中的本机路径等字段已省略。
