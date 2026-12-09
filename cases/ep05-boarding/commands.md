# EP05 · 艰难上船 · 现场命令

[原速录像](clip.mp4) · [逐拍日志](steps.jsonl)

每行是演员的一次调用。片内时间按原速计算。负数表示命令在画面开始前已下达，片尾跨界的命令保留完整结束时间。

| 编号 | 片内开始 → 结束 | 实际命令 | 退出码 |
|---:|---|---|---:|
| 01 | −00:00.606 → 00:00.002 | `act.py run --take ep05-v1-d -- input.exe aim - 450 -530 100` | 0 |
| 02 | 00:00.002 → 00:00.642 | `act.py run --take ep05-v1-d -- input.exe move W+SP 500 -35 5` | 0 |
| 03 | 00:00.642 → 00:01.367 | `act.py run --take ep05-v1-d -- input.exe move SHIFT 550 60 -150` | 0 |
| 04 | 00:01.367 → 00:02.615 | `act.py run --take ep05-v1-d -- input.exe move A 1100 -350 340` | 0 |
| 05 | 00:02.615 → 00:03.863 | `act.py run --take ep05-v1-d -- input.exe move A 1200 90 280` | 0 |
| 06 | 00:03.863 → 00:05.111 | `act.py run --take ep05-v1-d -- input.exe move W+D 1200 105 70` | 0 |
| 07 | 00:05.111 → 00:06.370 | `act.py run --take ep05-v1-d -- input.exe move S+SHIFT 1500 370 -200` | 0 |
| 08 | 00:06.370 → 00:07.618 | `act.py run --take ep05-v1-d -- input.exe move W 1500 -55 95` | 0 |
| 09 | 00:07.618 → 00:08.877 | `act.py run --take ep05-v1-d -- input.exe move W+A 1500 -130 200` | 0 |
| 10 | 00:08.877 → 00:10.125 | `act.py run --take ep05-v1-d -- input.exe move S 1500 -240 230` | 0 |
| 11 | 00:10.125 → 00:10.818 | `act.py run --take ep05-v1-d -- input.exe move W+SHIFT 550 -285 -95` | 0 |
| 12 | 00:10.818 → 00:11.202 | `act.py run --take ep05-v1-d -- input.exe move W 1500 0 -490` | 0 |
| 13 | 00:11.202 → 00:12.461 | `act.py run --take ep05-v1-d -- input.exe aim - 1100 0 -580` | 0 |
| 14 | 00:12.461 → 00:13.613 | `act.py run --take ep05-v1-d -- input.exe aim - 1000 158 -54` | 0 |
| 15 | 00:13.613 → 00:18.125 | `act.py dwell --take ep05-v1-d --sec 4.3 --no-motion` | 0 |
| 16 | 00:18.117 → 00:19.205 | `act.py run --take ep05-v1-e -- input.exe move W 950 25 42` | 0 |
| 17 | 00:19.205 → 00:19.898 | `act.py run --take ep05-v1-e -- input.exe move W+SP 540 15 -15` | 0 |
| 18 | 00:19.898 → 00:20.623 | `act.py run --take ep05-v1-e -- input.exe move W+SHIFT 540 25 -90` | 0 |
| 19 | 00:20.623 → 00:20.890 | `act.py eva --take ep05-v1-e watch` | 0 |
| 20 | 00:20.890 → 00:22.149 | `act.py run --take ep05-v1-e -- input.exe move W 1450 15 126` | 0 |
| 21 | 00:22.149 → 00:23.407 | `act.py run --take ep05-v1-e -- input.exe move A 1400 -220 160` | 0 |
| 22 | 00:23.407 → 00:24.666 | `act.py run --take ep05-v1-e -- input.exe move A 1450 -370 205` | 0 |
| 23 | 00:24.666 → 00:25.306 | `act.py run --take ep05-v1-e -- input.exe move SHIFT 500 -100 105` | 0 |
| 24 | 00:25.306 → 00:26.565 | `act.py run --take ep05-v1-e -- input.exe move A 1400 -560 90` | 0 |
| 25 | 00:26.565 → 00:27.813 | `act.py run --take ep05-v1-e -- input.exe move W+D 1450 105 10` | 0 |
| 26 | 00:27.813 → 00:28.101 | `act.py run --take ep05-v1-e -- input.exe move D 1450 290 -65` | 0 |
| 27 | 00:28.101 → 00:28.741 | `act.py run --take ep05-v1-e -- input.exe aim - 500 225 -125` | 0 |
| 28 | 00:28.741 → 00:29.999 | `act.py run --take ep05-v1-e -- input.exe move W 1200 150 -25` | 0 |
| 29 | 00:29.999 → 00:30.714 | `act.py run --take ep05-v1-e -- input.exe move W+SHIFT 540 -20 -50` | 0 |
| 30 | 00:30.714 → 00:31.429 | `act.py run --take ep05-v1-e -- input.exe move W+SP 550 -12 -30` | 0 |
| 31 | 00:31.429 → 00:32.666 | `act.py run --take ep05-v1-e -- input.exe move W 1200 -5 -15` | 0 |
| 32 | 00:32.666 → 00:33.381 | `act.py run --take ep05-v1-e -- input.exe move SHIFT 550 0 -130` | 0 |
| 33 | 00:33.381 → 00:34.639 | `act.py run --take ep05-v1-e -- input.exe move W 1450 37 15` | 0 |
| 34 | 00:34.639 → 00:35.610 | `act.py run --take ep05-v1-e -- input.exe move D 1000 100 190` | 0 |
| 35 | 00:35.610 → 00:36.399 | `act.py run --take ep05-v1-e -- input.exe move D 1100 -60 15` | 0 |
| 36 | 00:36.399 → 00:37.039 | `act.py run --take ep05-v1-e -- input.exe move D+SHIFT 540 -50 -105` | 0 |
| 37 | 00:37.039 → 00:38.287 | `act.py run --take ep05-v1-e -- input.exe move W+A 1450 -100 25` | 0 |
| 38 | 00:38.287 → 00:39.098 | `act.py run --take ep05-v1-e -- input.exe move W 1400 0 -12` | 0 |
| 39 | 00:39.098 → 00:40.357 | `act.py run --take ep05-v1-e -- input.exe move W 1250 -65 -25` | 0 |
