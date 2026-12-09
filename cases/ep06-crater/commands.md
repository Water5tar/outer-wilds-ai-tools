# EP06 · 逃离陨石坑 · 现场命令

[原速录像](clip.mp4) · [逐拍日志](steps.jsonl)

每行是演员的一次调用。片内时间按原速计算。负数表示命令在画面开始前已下达，片尾跨界的命令保留完整结束时间。

| 编号 | 片内开始 → 结束 | 实际命令 | 退出码 |
|---:|---|---|---:|
| 01 | −00:01.175 → 00:00.105 | `act.py run --take ep06-v5-c -- input.exe move SHIFT 1150 0 -45` | 0 |
| 02 | 00:00.105 → 00:02.238 | `act.py run --take ep06-v5-c -- input.exe move W 1730 0 25` | 0 |
| 03 | 00:02.238 → 00:03.059 | `act.py look --take ep06-v5-c --pitch -46 --yaw 16` | 0 |
| 04 | 00:03.059 → 00:06.163 | `act.py run --take ep06-v5-c -- signalscope.py sweep` | 0 |
| 05 | 00:06.163 → 00:07.177 | `act.py run --take ep06-v5-c -- input.exe move W+D+SHIFT 700 0 0` | 0 |
| 06 | 00:07.177 → 00:09.257 | `act.py run --take ep06-v5-c -- input.exe move W+D 1850 0 0` | 0 |
| 07 | 00:09.257 → 00:10.686 | `act.py run --take ep06-v5-c -- input.exe move W+CTRL 650 0 0 move W 650 0 0` | 0 |
| 08 | 00:10.686 → 00:11.603 | `act.py run --take ep06-v5-c -- input.exe move SHIFT 620 0 0` | 0 |
| 09 | 00:11.603 → 00:12.211 | `act.py look --take ep06-v5-c --pitch 6` | 0 |
| 10 | 00:12.211 → 00:14.430 | `act.py run --take ep06-v5-c -- input.exe move W 1900 5 9` | 0 |
| 11 | 00:14.430 → 00:14.942 | `act.py look --take ep06-v5-c --yaw 45 --pitch -40` | 0 |
| 12 | 00:14.942 → 00:17.129 | `act.py run --take ep06-v5-c -- input.exe move W+SP 320 0 -40 move W 1550 5 -45` | 0 |
| 13 | 00:17.129 → 00:21.043 | `act.py run --take ep06-v5-c -- signalscope.py sweep` | 0 |
| 14 | 00:21.043 → 00:23.123 | `act.py run --take ep06-v5-c -- input.exe move W+SP 340 0 -45 move W+SHIFT 740 0 -60 move W 790 0 -40` | 0 |
| 15 | 00:23.123 → 00:23.934 | `act.py look --take ep06-v5-c --pitch 65` | 0 |
| 16 | 00:23.934 → 00:25.673 | `act.py run --take ep06-v5-c -- input.exe move SHIFT 1450 0 0` | 0 |
| 17 | 00:25.673 → 00:27.379 | `act.py run --take ep06-v5-c -- input.exe move W+D 1400 130 0` | 0 |
| 18 | 00:27.379 → 00:29.459 | `act.py run --take ep06-v5-c -- input.exe move W+SHIFT 1250 0 0 move W 550 0 0` | 0 |
| 19 | 00:29.459 → 00:30.334 | `act.py look --take ep06-v5-c --yaw 75 --pitch -20` | 0 |
| 20 | 00:30.334 → 00:32.553 | `act.py run --take ep06-v5-c -- input.exe move D 1900 90 0` | 0 |
| 21 | 00:32.553 → 00:33.545 | `act.py look --take ep06-v5-c --yaw -85 --pitch 78` | 0 |
| 22 | 00:33.534 → 00:33.630 | `act.py look --take ep06-v5-c --yaw 163 --pitch 12` | 1 |
| 23 | 00:33.650 → 00:33.703 | `act.py look --take ep06-v5-c-cont --yaw 160 --pitch 12` | 1 |
| 24 | 00:33.703 → 00:34.141 | `act.py run --take ep06-v5-c-cont -- input.exe move Q 180 0 0` | 0 |
| 25 | 00:34.141 → 00:35.677 | `act.py look --take ep06-v5-c-cont --yaw 158 --pitch 12` | 0 |
| 26 | 00:35.677 → 00:36.221 | `act.py look --take ep06-v5-c-cont --pitch -38` | 0 |
| 27 | 00:36.221 → 00:38.429 | `act.py run --take ep06-v5-c-cont -- input.exe move W+SP 300 -20 0 move W+SHIFT 1150 -24 0 move W 425 0 0` | 0 |
| 28 | 00:38.429 → 00:40.231 | `act.py run --take ep06-v5-c-cont -- input.exe move W+CTRL 1650 15 18` | 0 |
| 29 | 00:40.231 → 00:42.077 | `act.py run --take ep06-v5-c-cont -- input.exe move CTRL 1500 0 0` | 0 |
| 30 | 00:42.077 → 00:43.943 | `act.py dwell --take ep06-v5-c-cont --sec 1.7 --no-motion` | 0 |
| 31 | 00:43.943 → 00:44.861 | `act.py run --take ep06-v5-c-cont -- input.exe move S+SHIFT 680 0 -50` | 0 |
| 32 | 00:44.861 → 00:45.511 | `act.py look --take ep06-v5-c-cont --pitch 32` | 0 |
| 33 | 00:45.511 → 00:46.407 | `act.py run --take ep06-v5-c-cont -- input.exe move D+SHIFT 600 155 0` | 0 |
| 34 | 00:46.407 → 00:47.026 | `act.py look --take ep06-v5-c-cont --yaw 42 --pitch -30` | 0 |
| 35 | 00:47.026 → 00:55.090 | `act.py cabin --take ep06-v5-c-cont board` | 1 |
| 36 | 00:55.090 → 00:57.266 | `act.py run --take ep06-v5-c-cont -- input.exe move W+SP 320 -35 0 move W+SHIFT 1250 -35 0 move W 320 0 0` | 0 |
| 37 | 00:57.266 → 00:58.930 | `act.py run --take ep06-v5-c-cont -- input.exe move W+D 1350 75 0` | 0 |
| 38 | 00:58.930 → 01:01.053 | `act.py run --take ep06-v5-c-cont -- input.exe move S+CTRL 1800 0 90` | 0 |
| 39 | 01:01.053 → 01:01.767 | `act.py look --take ep06-v5-c-cont --pitch -78` | 0 |
| 40 | 01:01.767 → 01:03.133 | `act.py run --take ep06-v5-c-cont -- input.exe move A+SHIFT 310 0 0 move A 750 -30 0` | 0 |
| 41 | 01:03.133 → 01:04.189 | `act.py look --take ep06-v5-c-cont --yaw -36 --pitch 30` | 0 |
| 42 | 01:04.189 → 01:05.778 | `act.py run --take ep06-v5-c-cont -- input.exe move W+D+SHIFT 1400 120 0` | 0 |
| 43 | 01:05.778 → 01:07.975 | `act.py run --take ep06-v5-c-cont -- input.exe move W 1950 84 146` | 0 |
