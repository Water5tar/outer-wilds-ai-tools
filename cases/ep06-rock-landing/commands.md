# EP06 · 在岩层内部找地方停船 · 现场命令

[原速录像](clip.mp4) · [逐拍日志](steps.jsonl)

每行是演员的一次调用。片内时间按原速计算。负数表示命令在画面开始前已下达，片尾跨界的命令保留完整结束时间。

| 编号 | 片内开始 → 结束 | 实际命令 | 退出码 |
|---:|---|---|---:|
| 01 | −00:15.843 → 00:20.274 | `act.py reach --take ep06-v5-i 0.500 0.768 --land` | 0 |
| 02 | 00:20.274 → 00:20.743 | `act.py run --take ep06-v5-i -- input.exe move C 160 0 0` | 0 |
| 03 | 00:20.743 → 00:25.223 | `act.py dwell --take ep06-v5-i --sec 4.2` | 0 |
| 04 | 00:25.223 → 00:31.655 | `act.py dwell --take ep06-v5-i --sec 6.1` | 0 |
| 05 | 00:31.650 → 00:31.746 | `act.py look --take ep06-v5-j --yaw -12 --pitch -7` | 1 |
| 06 | 00:31.746 → 00:31.863 | `act.py run --take ep06-v5-j -- input.exe move NONE 750 -100 65` | 1 |
| 07 | 00:31.863 → 00:32.631 | `act.py pilot --take ep06-v5-j nudge-left` | 0 |
| 08 | 00:32.631 → 00:33.197 | `act.py pilot --take ep06-v5-j landing-view` | 0 |
| 09 | 00:33.197 → 00:53.271 | `act.py reach --take ep06-v5-j 0.315 0.81 --land --audio-ear` | 0 |
| 10 | 00:53.271 → 01:13.367 | `act.py reach --take ep06-v5-j again --audio-ear` | 0 |
