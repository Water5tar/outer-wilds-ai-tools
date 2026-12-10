# 🚀 GPT 玩《星际拓荒》｜AI 操作工具箱 & 集思广益

在《GPT 玩〈星际拓荒〉》系列里，这位“航天员”玩游戏的姿势相当硬核：**她每回合只看一张游戏截图，决定下一步干嘛；而她思考的时候，整个太阳系都会为她按住暂停键 ⏸️**。

这里开源的，就是帮她把脑子里的“我想往左走两步 / 飞去那个坑 / 贴着地面降落”，翻译成游戏里真实转头、迈腿、喷气和开飞船动作的一整套 **Python 脚本 + OWML 游戏模组 + 离线测试**。

不过老实讲：GPT 推理宇宙真相的时候思路飞起，**一到走路、跳坑、登船和找地方停飞船，操作就经常像刚出厂的航天员——甚至让人血压拉满 😅**。  
与其闭门造车硬调参数，不如把全套工具和翻车现场打包开源，欢迎各位大佬、玩家和 Agent 玩家一起来**集思广益**！

## 🎬 她到底是怎么一帧一帧玩游戏的？

1. **冻住时间看画面**：游戏画面与原声时钟一起冻结，把当前截图（以及她刚干完上一拍的回执）交给她慢慢想。
2. **下达一拍动作**：她可以按键盘鼠标、点画面上的某个落脚点、调出地形/足迹图，或者让飞船飞向某块平地。
3. **放行 → 再冻结**：游戏继续跑一小段，执行完再立刻冻住，把新截图和动作结果交回她手上，进入下一回合。

## 🔥 先看三段“血压拉满”的实拍名场面

为了让大家一眼看懂问题出在哪，我们从 EP05 和 EP06 里切出了三段**“走得非常之曲折”**的实拍片段。每段都带**原速录像（含游戏原声）、拼图截图、逐条命令清单，以及带原声时钟的底层执行日志**：

| 翻车名场面 | 原速录像 & 画面拼图 | 命令 & 现场日志 |
|---|---|---|
| [EP05 · 艰难上船](cases/ep05-boarding/README.md)<br>在紫色光束入口旁疯狂横跳。最离谱一拍：她要求按住向右 `1.45` 秒，游戏只挪了 `0.288` 秒就急刹车停住。 | [39.72 秒录像](cases/ep05-boarding/clip.mp4) · [画面拼图](cases/ep05-boarding/frames.jpg) | [命令](cases/ep05-boarding/commands.md) · [日志](cases/ep05-boarding/steps.jsonl) |
| [EP06 · 逃离陨石坑](cases/ep06-crater/README.md)<br>船就在头顶，她站船底发出登船命令——结果 `8` 秒过去，飞船距离从 `11` 米一路飙到了 `63` 米 🚀 | [67.42 秒录像](cases/ep06-crater/clip.mp4) · [画面拼图](cases/ep06-crater/frames.jpg) | [命令](cases/ep06-crater/commands.md) · [日志](cases/ep06-crater/steps.jsonl) |
| [EP06 · 在岩层内部找地方停船](cases/ep06-rock-landing/README.md)<br>脑洞大开想把船停在岩层内部！对着同一个目标连续飞了两次各约 `20` 秒，全精准停在 `75.16` 米和 `75.14` 米处动弹不得。 | [73.37 秒录像](cases/ep06-rock-landing/clip.mp4) · [画面拼图](cases/ep06-rock-landing/frames.jpg) | [命令](cases/ep06-rock-landing/commands.md) · [日志](cases/ep06-rock-landing/steps.jsonl) |

> 注：这三段在正片剪辑里都被作者开了 `2 倍速` 快进，各个案例页里还原封不动保留了当时的“血压吐槽”。

## 🎥 修完以后，她现在怎么走？

这次把四处都搬进了测试档，用节目里平时的指令原速录了一遍。三段正片翻车现场和测试档复拍可以直接对照。

| 场面 | 当时 | 现在实机跑出来的样子 |
|---|---|---|
| 紫光入口横移 | [正片原速](cases/ep05-boarding/clip.mp4)，`1.45` 秒的横移在 `0.288` 秒被切断 | 同一条横移指令走完了，重力换方向只留一句提醒。[复拍](cases/ep05-boarding/after/clip.mp4) · [命令](cases/ep05-boarding/after/commands.md) · [日志](cases/ep05-boarding/after/steps.jsonl) |
| 飞船就在头顶 | [正片原速](cases/ep06-crater/clip.mp4)，`11` 米一路漂到 `63` 米 | 背包先消掉侧漂，之后光束接力，一条命令 `4.13` 秒进舱。[复拍](cases/ep06-crater/after/clip.mp4) · [命令](cases/ep06-crater/after/commands.md) · [日志](cases/ep06-crater/after/steps.jsonl) |
| 岩壁旁停船 | [正片原速](cases/ep06-rock-landing/clip.mp4)，重复进场两次，各约 `20` 秒 | 岩台接地就及时收手，真推不动也会把操纵交回来。[接地复拍](cases/ep06-rock-landing/after/clip.mp4) · [命令](cases/ep06-rock-landing/after/commands.md) · [日志](cases/ep06-rock-landing/after/steps.jsonl) · [受阻复拍和回执](cases/ep06-rock-landing/README.md#修完以后) |
| 锁了目标还盯半天 | 工具原来等船头转进目标的 `25°` 以内才按巡航键 | 开阔航线直接启程。船头偏着约 `134°`，`0.45` 秒内游戏就接手了。[案例与画面](cases/autopilot-start/README.md) · [复拍](cases/autopilot-start/after/clip.mp4) · [命令](cases/autopilot-start/after/commands.md) · [日志](cases/autopilot-start/after/steps.jsonl) |

## 💡 我们最想听大家支招的方向

写过游戏、玩过 VLM / Embodied Agent，或者从实拍里看出了门道，都欢迎来支招。提新思路时，请带上让你想到它的那一帧、那条日志，或一组能重做的操作。

- **球面/低重力移动怎么“丝滑”起来？** 一边按住 `W` 移动、一边跳+喷气滞空，怎么既少打滑、少摔死，又不会动不动触发“安全刹车”把动作砍成碎片？（参考 `EP05 · 艰难上船`）
- **为什么“看似走过去”了实际却越走越远？** 自动登船、贴近目标和防卡死机制之间怎么配合，才能别把人送飞或者卡在 `blocked` 里？（参考 `EP06 · 逃离陨石坑`）
- **怎么给模型反馈“到底被什么挡住了”？** 当停在半空 `75` 米处动不了时，怎么给 AI 既清楚又不剧透的环境提示，别再连着两拍撞同一堵空气墙？（参考 `EP06 · 在岩层内部找地方停船`）
- **全新的操作抽象**：除了“看图选点 / 模拟按键”，你觉得视觉模型玩这种 3D 太空探索游戏还能怎么给手脚？

## 🧰 仓库里目前都造了些啥工具？

仓库里的源码已更新到上面四段测试档复拍用的版本。原版代码和日志也能按版本回查。[版本说明](SNAPSHOT.md) · [参与与贡献指南](CONTRIBUTING.md)

### 1. 走路、喷气和开飞船

| 工具模块 | 它是干嘛的 |
|---|---|
| [键鼠输入](tools/input.cs) · [视角控制](mod/CameraInput.cs) · [步行](tools/walk.py) | 最基础的手脚：按什么键、按几毫秒、转多少视角，能把前进、转头、起跳和喷气揉成一个连贯动作。 |
| [画面选点](tools/point.py) · [接近目标](mod/Approach.cs) · [定点跳跃](mod/DirectedJump.cs) | 懒人移动大法：在截图上点一块地、人物脚边或想去的台阶，工具帮她估落点、走过去或试着跳过去；窄梯和重力变化处也有专门的贴近逻辑。 |
| [连续赶路](tools/flow.py) · [岔路探索](tools/explore.py) · [路线录制与重走](tools/trail.py) | 跑图三件套：沿着选定方向多走几步、在岔路口挑方向，还能把真实走过的路径录下来，方便之后从同一起点重走做对照。 |
| [太空服喷气与刹车](tools/eva.py) · [空中读数](mod/AirMotion.cs) | 太空杂技组：朝面对方向短推、读取身体往哪边漂并反向刹车，失重时还能对锁定参照物匹配速度。 |
| [起身、升降机和船舱交互](mod/PointNavigation.cs) | 进出载具一条龙：营地起身、按发射台升降机、踩船底紫色光束登船、穿脱宇航服或出舱，以角色真进舱才算登船成功。 |
| [驾驶](tools/flight.py) · [悬停](mod/ShipAltitudeHold.cs) · [航路检查](mod/FlightSafety.cs) | 飞船中控台：起飞、微调、刹车、拉升、定高悬停或用原版自动驾驶，记录高度、速度和起落架触地情况，航线上挡路了也会提醒。 |
| [降落镜选点](mod/LandingScreen.cs) · [选点着陆](mod/SelectedFlight.cs) | 望远镜停船法：在降落镜画面上戳一个点，换算成飞船要贴近的着陆坐标，顺便检查那儿能不能放下船、离得还有多远、停稳了没。 |

### 2. 找信号、认路和记住自己去过哪

| 工具模块 | 它是干嘛的 |
|---|---|
| [信号镜](tools/signalscope.py) · [侦察兵](tools/survival.py) | 探索好搭档：信号镜会转一圈对比哪边信号更强再对准；侦察兵能原地发射、咔嚓拍照，并一张张核对监视屏有没有新画面。 |
| [附近的交互物](tools/interactables.py) · [文字可见性](mod/NomaiTextVisibility.cs) | 防瞎神器：扫描身边有哪些能交互的东西、哪些还没看过，排查文字时还会核对视线有没有被石头挡住。 |
| [天体与方位](tools/known_bodies.py) · [脚下地形图](tools/terrain_map.py) · [岸边观察](mod/ShoreSurvey.cs) | 认路小助手：看已知天体方位、脚下支撑和周围坡面地形，画出哪儿能走、哪儿是断崖；下水游泳时还能顺便找最近的岸边。 |
| [永久足迹绿图](tools/visited_space.py) · [星球地图与标记](tools/planet_map.py) | 强迫症福音：按游戏档案把她真走过的空间涂成永久足迹绿图，也能看剖面、在星球图上打标，防止原地绕圈迷路。 |
| [照片图鉴](tools/field_guide.py) · [地点见闻](tools/place_memory.py) · [重访提醒](tools/revisit_memory.py) | 个人相册系统：用亲手拍的截图给人物、装置和地标建卡记在对应地点，下次路过还能把当时看到啥翻出来提醒自己。 |
| [现场笔记与接档](tools/recording_notes.py) | 演员便签本：把当拍的一句原话、猜想或下一步计划记下来，下次续录直接接上刚才的想法和进度。 |

### 3. 给演员看图、录屏和赛后复盘

| 工具模块 | 它是干嘛的 |
|---|---|
| [逐步操作与看图](tools/act.py) · [动作回执](tools/actor_feedback.py) | 总控中枢：每拍动作执行完，交回冻结画面和回执；她能按需调足迹图、地貌图、降落镜或侦察兵照片，也能让游戏放行几秒读完文字或听段音乐。仓库还留着[早期的单图转述工具](tools/actor_frame.py)，附带最近五步和笔记。 |
| [游戏与原声暂停](tools/capture_pause.py) · [原声采集](tools/master_audio.py) · [接档恢复](tools/quota_checkpoint.py) | 时间静止器：思考时连画面带原声一起冻住，每次放行/冻结都记下原声时钟，确保命令和录像严丝合缝，续录也能从冻结现场接着来。 |
| [录屏设备选择](tools/capture_device.py) · [逐拍验画](tools/picture_guard.py) | 录屏防卡死哨兵：挑录屏设备和备用编码器，把录下的画面和游戏窗口做交叉核对；怀疑主路卡画时立刻查备用录像。 |
| [跳跃分拍录制](tools/jump_recording.py) · [旧版下坠续步](tools/airborne_step.py) · [冰面辅助旧版](tools/ice_drive.py) | 特殊动作遗留件：支持把一次跳跃拆成多拍分段验画；旧版下坠续步与冰面辅助也还留在仓库里（EP06 实拍走冰面已经改用普通移动键了）。 |
| [现场变化提示](mod/ObservationWatch.cs) · [过场记录](mod/TransitionProof.cs) · [飞行日志动画计时](mod/ShipLogRecordingClock.cs) | 细节控补丁：记录脚下支撑/加速度变化与过场时刻；打开飞行日志时按实际游戏时间走动画，不会因为“思考暂停”导致淡入动画瞬间跳完。 |
| [场景修正](mod/IslandSeparation.cs) | 防穿模小修补：给特定两座浮岛加了横向避碰修正，防止它们靠太近互相挤到一块。 |
| [模组构建](mod/build-mod.ps1) · [降落镜校准](mod/read_landing_screen.py) · [离线测试](tests/run_tests.py) | 开发验证套件：从本机游戏提取降落镜几何参数，编译模组和键鼠工具并跑离线测试；另附[移动调用检查](tests/audit-movement.ps1)和[录制补丁装卸检查](tests/verify-capture-harmony.py)。 |

## 🧪 想在本地跑跑离线测试？

不用打开游戏也能跑整套编译与离线逻辑测试！准备好 **Windows 64 位**、**Python**、**.NET Framework 4.x 编译器**、你自己的 **PC 版《星际拓荒》** 以及 **OWML**（录制版本模组清单使用 `OWML 2.16.2`），然后在仓库根目录执行（把路径换成你自己的）：

~~~powershell
$env:OW_GAME_DIR = 'X:\SteamLibrary\steamapps\common\Outer Wilds'
$env:OWML_DIR = 'X:\OuterWildsModLoader'
python -m pip install -r requirements.txt
python tests/run_tests.py
~~~

脚本会在临时目录里自动编译模组、键鼠输入工具并跑完移动/逻辑测试，最后看到测试总数和 `OK` 就说明环境妥妥的啦 🎉  
降落镜校准用到的屏幕几何数据会在编译时从你本机游戏读取并核对数据指纹；如果你装的游戏版本不一致，构建脚本也会老实告诉你哪些资源不兼容。

> ⚠️ **剧透提示 & 复现说明**：  
> - 原版案例的命令来自节目原速底片，复拍命令来自隔离测试档。复现时可以对照对应版本、开录画面和起始站位。
> - **C# 源码里的部分游戏类名可能会剧透后续内容**，还没通关《星际拓荒》的小伙伴请谨慎点开源码文件哦 👀  
> - 更多源码版本指纹与移植边界可见 [版本说明](SNAPSHOT.md)。

## 🤝 欢迎一起折腾！

在仓库上方点 **Issues → New issue**，可以选「实拍案例反馈」或「有依据的改进建议」。**一张带时间的画面、一条能定位的日志，或一组能重做的步骤，任选一样就能开聊。** 具体格式见[参与与贡献指南](CONTRIBUTING.md) ✨

## 许可与素材

本项目自写的工具、模组、测试代码及其使用文档采用 [MIT 许可证](LICENSE)。欢迎修改、分发和商用，分发时请保留版权声明和许可文本。第三方依赖沿用各自的许可。

案例中的正片实拍、复拍录像、截图和原声用于对照操作过程，单独作为案例素材提供，不在 MIT 授权范围内。游戏画面、音乐与音效的权利归各自权利人。本项目是玩家制作的非官方工具。[Mobius Digital 同人内容政策](https://www.mobiusdigitalgames.com/fan-content-policy.html)
