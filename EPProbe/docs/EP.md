# EP 专用读数和帮手

EPProbe 里只对 BarotraumaEP 有意义的读数和帮手. 代码在 `CSharp/EP/`, 通过扩展入口 `IProbeExtension` 挂进来. 接口的完整参数以 `GET /help` 末尾的 "Extensions" 一节为准.

线程, 并行次数, 强制路径两端都有; 模块耗时, 压力场景, 串并行对比只有服务端.

客户端的虚拟输入 (`Input.md`) 在 EP 构建里用 `CSharp/EP/EPInput.cs`, 不编 `Shared/Input.cs`: EP 的 `PlayerInput` 把鼠标键盘状态放在每个线程各一份的私有对象里, 所以改为替换它的平台采样 (`ReadPlatformSample`). 脚本和上游一样每个更新步推进一次 (插件钩子 `PluginOnPreUpdateDelegate`, 在这一步的 `PlayerInput.Update` 之前), 不按帧推进: 帧率常是更新步的几倍, 只按一帧的键会落在没有更新步的帧里被漏掉. 单人回合里模拟线程收到的是排队的按键变化, 不受帧率影响. 用法和脚本语法不变.

## 一览

| 接口 / 帮手 | 主线程 | 作用 |
|---|---|---|
| `GET /ep` = `P.EP.Status()` | 是 | 总览: 线程, 强制模式, 加载以来 Hull/Gap 批处理走并行和串行的步数, 各 `RunParallel` 批次, 门槛, 当前工作量, 加载以来的模块耗时 |
| `GET /ep/window?ms=3000&threads=0` | 等待时不占 | 量一个时间窗 (`ms` 最长 120000): 更新步数, 各模块平均和单步最大耗时, Hull/Gap 并行和串行的步数及串行原因, `RunParallel` 批次, 开始和结束时参与计算的核数 (`computeLanes`); `threads=1` 再列出跑并行迭代的线程; EP 带诊断钩子时还有每个计算线程的负载和补丁执行器的开销 |
| `P.EP.BeginWindow(threads)` / `P.EP.EndWindow()` | 是 | 同上, 分两次 eval 用 (中间可以做别的操作) |
| `POST /ep/force?hull=&gap=` = `P.EP.Force(hull, gap)` | 是 | 强制 Hull 水体批处理 / Gap 批处理的路径: `auto` (EP 自己判断), `parallel`, `serial`. 省略 = 不变. 返回之前和现在的模式 |
| `P.EP.Threads()` | 是 | 只看线程部分 |
| `P.EP.Workload()` | 是 | 只看工作量和门槛相关的现状 |
| `P.EP.Stress(extraSubs, flood, breach, openDoors, freeze, subName)` | 是 | 服务端压力场景 (只在探针开的沙盒回合里) |
| `P.EP.Compare(steps, seed)` | 是 | 服务端串行和并行结果对比 (只在探针开的沙盒回合里) |

`/ep` 和 `/ep/window` 用 GET 或 POST 都行 (`tools/probe.ps1` 只对内置的读接口默认用 GET, 不带 body 时它对 `/ep` 发 POST).

## EP 的诊断钩子

EP 用 Debug 编译, 或 Release 加 `EPPROBE` 编译 (设环境变量 `EPProbe=true` 再编, 不要用 `-p:`, 见 EP 仓库根目录的 `Directory.Build.targets`) 时, 本体里有几处只读的记录 (`#if DEBUG || EPPROBE`). EPProbe 加载时用反射找它们, `GET /ep` 的 `epHooks` 说明找到了哪些. 找到时:

| 钩子 | EPProbe 用来做什么 |
|---|---|
| `HullGapUpdateBatch.HullDecisions` / `GapDecisions` | 时间窗的 `serialReasons` 用 EP 自己记的原因 (`serialReasonsSource: "ep"`), 不再事后重查; 另给 `epParallelSteps`, `epLast` (最后一步的决定) 和 `epLastBlockerId` (挡住并行的船舱或缺口的实体 ID, 可以用 `Entity.FindEntityByID` 查) |
| `ParallelPatchExecutor` 的统计 | 时间窗的 `patchExecutor`: 转发的回调数, 调用方共等了多久 (含排队, 执行, 唤醒), 执行器实际跑了多久, 每次平均等待 |
| `CoreWorkers` 每个计算线程的统计 | 时间窗的 `computeThreads`: 每个核的计算线程被叫醒的批次数, 跑的迭代数, 忙的时间. 用来看负载是否均衡 |

没找到时 (普通 Release 的 EP) 照旧用下文说的补丁和事后重查, 时间窗里没有 `computeThreads` 和 `patchExecutor`. 时间窗报的是两端的差, 窗口进行中不要调 EP 那边的 `Reset*` 方法. 在 eval 里也可以直接读: `MapEntity.hullGapUpdateBatch.GapDecisions.ToString()`, `ThreadManager.Current.workers.DescribeStatistics()`, `ThreadManager.Current.patches.DescribeStatistics()`.

EP 记的原因名 (`HullGapBatchDecision`) 和下文探针重查的原因名对应关系: `TooFewEntities` = `hulls<` / `gaps<`, `NoSimulationScope`, `WaitingToRecheck` = `retry-delay`, `TooFewWaveSamples`, `TooFewFloodSources`, `BlockedByModPatches` = `mod-patches`, `HullNotBatchable`, `GapNotParallelSafe`, `UnsupportedTopology` = `topology`, `TooFewJobs` = `substantial-jobs<2` / `non-empty-jobs<2`, `TooFewGroups` = `groups<2`, `NotEnoughFloodWork` = `flood-work`. 被 `Force(serial)` 跳过的步 EP 不记, 时间窗里照样算作 `forced-serial`.

## 线程

来自 `ThreadManager.Current`, 它的 `CoreWorkers` 和 `ParallelPatchExecutor` (直接读私有字段, 只读):

- `mainThread`, `currentThread`, `currentIsMain`; `startupWarning` (`-forceusecore` 在 macOS 上的降级提示等); 命令行里的 `-corecount` / `-forceusecore`.
- `workers.lanes`: 每个选中的物理核一条: 核号, 性能等级, 逻辑 CPU, 是否参与计算 (`compute`), 是否给专用线程用 (`dedicatedSlot`), 上面有几个专用线程, 计算线程 (第一次 `RunParallel` 时才创建, 名字 `EP compute (core N)`). `hybrid` = 大小核. `dedicatedThreads`: 用 `StartScopedThread` 起的长期线程 (本机线程号和核).
- `patchExecutor.thread`: 并行段里的 Harmony 回调被转去执行的专用线程 `EP Harmony patches`, 随 `ThreadManager` 创建. 第一次有回调从并行段里被转发时, 它把一个选中的核占成专用核 (`dedicatedThreads` 多一条, 那条 lane 的 `compute` 变 false, 但至少留一个计算线程), 一直占到进程结束, 撤掉补丁也不还.
- `P.EP.Threads()` 以外, 时间窗和 `Compare` 的结果里也有 `computeLanes` (`compute` 现在参与计算的核数, `computeThreads` 计算线程数 (开 `-enablehyperthreading` 时一个核有多个), `selected` 选中的核数, `dedicatedThreads` 专用线程数; 时间窗给开始和结束两份).
- `shouldDispatchParallelPatchHere` / `onPatchExecutorHere` / `computeWorkerHere`: 在执行这次请求的线程上取的值. 请求在主线程执行, 所以总是 false; 并行段里的值见 `/ep/window?threads=1` 的 `parallelThreads`.
- `environmentProcessorCount`: `HullGapUpdateBatch` 用它决定 Hull 任务数 (`min(船舱数, 它, 8)`) 和是否允许并行 (至少 2).

**测性能前**: 挂过会在并行段里被调用的补丁 (例如给 `Hull.UpdateWater` 挂后缀) 之后, 计算线程会永久少一个 (同构 CPU 或 `-forceusecore` 选的核少时最明显, 3 个核时从 3 个变 2 个). 之后的并行耗时不能和之前的直接比; 要测性能就重启服务端, 并核对结果里的 `computeLanes.compute`.

## 模块耗时

来源是服务端的 `GameMain.PerformanceCounter` (`ServerPerformanceMetrics`). 它的计数会被清零: `ServerPerformanceMonitor.PublishIfDue` 在主线程上, 每轮主循环的更新步之后, 每秒最多一次调 `Drain` (性能面板关着也照样调), `Drain` 把总时间, 次数, 最大值清零. 直接读数组只能读到 "上次清零以来" 的值.

EPProbe 的做法 (所以 EP 里不需要为此加钩子):

- 插件加载时给 `ServerPerformanceMetrics.Drain` 挂前缀, 清零前把总时间和次数加到自己的累计里. "自己的累计 + 当前数组" 是从加载起单调增加的值.
- 时间窗的平均值 = 窗口两端累计值的差 / 次数差, 和 `Drain` 什么时候发生无关.
- 单步最大值: 时间窗进行中, 每个更新步结束时 (探针的 post-update 钩子) 取一次累计值, 两次之间的差就是这一步的耗时, 取最大. 也和 `Drain` 无关.

数字的含义:

- `samples` 是记录次数. 除 `Update` 外每个模块每个更新步记一次; `Update` 是整个更新步 (`GameMain.Run` 里的 `Measure(Update)`), 所以 `samples` 应该等于 `updateSteps`.
- `Update` 包含 post-update 钩子, 也就是探针自己的工作 (执行 `/eval`, 每步的采样). 时间窗进行中别做重的 eval, 否则 `Update` 的最大值是探针自己造成的. `Update` 在钩子之后才记, 所以它比其他模块晚一步.
- `MapEntities` 是 `MapEntity.UpdateAll` 整体: 船舱, 墙, 缺口 (含 Hull/Gap 批处理), 电力, 全部物品. 物品多时它主要是物品更新, Hull/Gap 的部分看 `runParallel` 的批次耗时.
- 单位: 毫秒. `GET /ep` 里的 `modulesSinceLoad` 从插件加载时的那一窗开始算, 不精确, 只做参考.

## 并行活动

插件加载时 (开局之前) 挂的补丁:

| 目标 | 补丁 | 做什么 |
|---|---|---|
| `HullGapUpdateBatch.TryUpdateHulls` | 前缀 + 后缀 | 计数 (每个更新步一次); 记返回值 = 这一步 Hull 水体走了并行还是串行; 强制模式 |
| `HullGapUpdateBatch.TryUpdate` | 前缀 + 后缀 | 同上, Gap |
| `ThreadManager.WorkScope.RunParallel` | 前缀 + 后缀 | 每个批次名 (`Hull water simulation`, `Gap simulation`, 服务端有客户端时 `Select client position updates`, 客户端 `DXT5 texture compression`) 的批次数, 迭代数, 墙钟时间 |

- **不会被内联绕过**: 补丁在加载时就挂好 (见 [Recipes/Scripting.md](Recipes/Scripting.md) "eval 里挂补丁"), 而且三个目标都是带异常处理的大方法, .NET 8 的 JIT 不内联它们.
- **不影响 EP 的判断**: 三个目标都不在 `ModCompability` 的名单里, 挂了补丁不会让 EP 关掉并行路径.
- **和 `ParallelHarmonyPatches` 的关系**: 这三个方法都在主线程上被调用, 不在并行段里, 所以 EP 的包装看到 `ShouldDispatchParallelPatch == false`, 直接在调用线程上执行回调, 不经过专用线程.
- **开销**: 平时每个更新步几次计数. 打了补丁的 `TryUpdateHulls` / `TryUpdate` 每次调用约多 30 ns, 每步两次; `RunParallel` 每批次多一次 `Stopwatch` 和一个锁. 相对 16.7 ms 的更新步可以忽略.
- **串行原因** (`serialReasons`) 只在时间窗进行中算. EP 带钩子时用 EP 自己记的 (见上文 "EP 的诊断钩子"), 下面说的是没有钩子时: 串行的那一步, 后缀按 `TryUpdateHulls` / `TryUpdate` 里的顺序重新检查一遍条件, 记第一个不满足的. 实际的键名可能带括号说明 (例如 `retry-delay (substantial-jobs<2 recently)`), 按前缀对下表. 要遍历船舱或缺口, 所以平时不算. 是事后推断, 不是 EP 自己报的: 等待计数 (`retry-delay`) 在拓扑同一步被清掉的少数情况下会归错类.

| 原因 | 意思 |
|---|---|
| `hulls<32`, `gaps<1536` | 船舱 / 缺口总数不够 (`MinimumHulls`, `MinimumGaps`). 强制并行时门槛是 `hulls<2`, `gaps<2` |
| `no-simulation-scope` | EP 的并行模拟环境不可用 (`HullGapUpdateBatch.GetSimulationScope()` 为 null) |
| `active-wave-samples<8192` | 有水的船舱的波形采样点总数不够. 一个船舱的采样点 = 宽度 / 32 + 1, 只在船舱有水 (更准确地说是水面在动) 时算 |
| `retry-delay` | Hull 上次判断工作量不够后的等待帧 |
| `flood-sources<16` | 正在外部进水 (连外面的缺口开着, 船舱满水且有致命压力, 这一步要更新) 的缺口不够 |
| `flood-work: ...` | 至少要两个连通组, 各自在这一步有 16 个以上进水缺口 (`MinimumFloodsPerGroup`) |
| `substantial-jobs<2`, `non-empty-jobs<2` (强制并行时) | Hull 任务里至少两个要有 512 个以上采样点. 同一个连通组的船舱落在同一个任务里, 一艘潜艇的船舱通常连成一组, 所以 **只有一艘潜艇时再大也很难触发 Hull 并行**, 要至少两个够大的连通部分 |
| `mod-patches`, `hull-not-batchable`, `gap-not-parallel-safe`, `topology`, `groups<2` | EP 的安全检查: 有 mod 补丁了相关方法; 船舱有火, 压舱藻, 或是 `Hull` 的子类; 缺口是 `Gap` 的子类, 或室内/室外状态变了 (缺口更新一次后恢复; 被禁用的缺口不更新, 会一直卡在这里, 整个 Gap 批处理强制也只能串行); 拓扑建不起来; 连通组少于两个 |
| `forced-serial` | 被 `Force(serial)` 跳过 |

`threads=1` 时, `RunParallel` 的前缀把每个批次的循环体包一层, 在执行迭代的线程上记下线程号, 名字, `CoreWorkers.IsComputeWorker`, `ShouldDispatchParallelPatch`, `ParallelPatchExecutor.OnExecutor` 和迭代次数. 每个迭代多一次字典查找, 只在时间窗里开.

## 强制路径

`Force(hull, gap)` 的三种模式:

- `parallel`: 用 `checkWorkload: false` 调批处理. 跳过工作量门槛 (船舱数, 采样点, 进水缺口, 等待帧), **EP 的安全检查照常**: 有火, 有 mod 补丁, 拓扑失败, 不到两个非空任务 / 连通组时仍然走串行, 原因会出现在 `serialReasons` 里.
- `serial`: 跳过批处理, `MapEntity.UpdateAll` 走它自己的串行循环. 和 EP 判断不够格时完全一样.
- `auto`: 恢复. 插件卸载时也会恢复 (补丁随之撤掉).

EP 的门槛是 `const`, 运行时改不了, 所以强制只能通过 `checkWorkload` 参数. `GET /ep` 的 `thresholds` 是运行时从 EP 程序集读的, EP 改了门槛不用重新编译 EPProbe.

## 压力场景 (服务端)

`P.EP.Stress(extraSubs: 0, flood: 1f, breach: 0.5f, openDoors: true, freeze: true, subName: null)`, 只在 `P.ServerStartSandbox()` 开的回合里能用 (服务器设置保护在生效, 不是战役); 要加潜艇时还要求没有客户端连着 (加载的潜艇不会同步给客户端). 按顺序:

1. `extraSubs` 艘 `subName` (默认主潜艇的设计, 最多 32) 加载到所有已加载潜艇的右边, 和主潜艇同一深度.
2. 之后作用于 **所有** 已加载的潜艇 (包括关卡里的遗迹, 信标站, 前哨): `freeze` 把它们变成静态刚体 (不下沉, 不互相撞); `openDoors` 打开所有门; `breach` 按比例打坏墙段 (每段一个新缺口, 选择是确定的); `flood` 把每个船舱灌到容积的这个比例 (最多 1.05).
3. 返回改了什么, 船舱和缺口数的变化, 现在的工作量.

让 Hull 自动走并行的一个参考场景: `P.EP.Stress(extraSubs: 10, subName: "Berilia", breach: 1f, flood: 1.05f)` (要有水船舱的采样点合计 >= 8192, 并且至少两个连通部分各 >= 512). Gap 在这个场景里进水的步会自动走并行.

加载潜艇时会打印一堆 `opdeco_diningtable` 之类的内容警告, 不是错误.

## 串行和并行的结果对比 (服务端)

`P.EP.Compare(steps: 60, seed: 1)`: 在一次 eval 里离线比较, 不靠两次真实运行 (真实运行的初始状态和随机数对不齐):

1. 记下所有 `Hull` 和 `Gap` 自己声明的值类型字段和基本类型数组 (水量, 波形, 压力, 致命压力, 氧气, 流量, 更新计数, 计时器 ...).
2. 按 `MapEntity.UpdateAll` 的串行写法跑 `steps` 步 (船舱逐个 `Update`, 然后缺口按每步一个固定的随机顺序 `Update`), 记结果; 还原; 再跑一遍串行, 证明这套对比本身是确定的.
3. 还原, 用 `HullGapUpdateBatch` (`checkWorkload: false`, 缺口顺序同上) 跑同样的步数, 记结果, 还原.
4. 逐字段比较 (浮点数按值比, 数组逐元素比), 列出前 20 个不同.

结果里 `verdict` 是 `IDENTICAL`, `DIFFERENT` 或 `INCONCLUSIVE` (批处理一次都没走并行). `sceneChanged` 说明这些步里场景确实在变, `restored` 说明还原后和开始时一致. 这些步不经过游戏主循环, 期间计数补丁暂停.

不比较的: `Hull`/`Gap` 以外的状态 (物理碰撞体, 网络事件, 角色), 引用类型字段. 还原也只还原比较的那些字段, 其他副作用 (例如 `RefreshOutsideCollider` 改的碰撞体) 留在世界里; 在测试回合里用, 用完结束回合.

## 回归示例

`tools/examples/regression/tests/ep/forced-parallel.cs`: 普通沙盒里强制两条路径并行 2 秒, 检查每一步都走了并行 (Gap 被上面说的禁用缺口挡住时不算失败), 并行迭代都在 EP 计算线程上, 没有错误日志, 模式能还原. 跑法 (服务端在大厅):

```
tools\examples\regression\run.ps1 -Filter 'ep/*' -StartRound
```
