# Ember Collision 使用手册

[English](README_EN.md)

Ember ECS 框架的碰撞包：宽相走 Burst 编译的 BVH 构建与 Morton 基数排序，
窄相生成接触流形，全部数据存在 World 托管 buffer 中，随 `World.Dispose()` 一并回收。

- **2D / 3D 统一**：维度由 `CollisionConfig.Dimension` 决定，不维护两套代码路径
- **7 种形状**：Sphere / Box / Capsule / Circle / Box2D / Capsule2D / Polygon2D
- **热路径零分配**：宽相、窄相、接触事件全程 Burst Job，scratch 由 World 托管

## 拉取包

在项目的 `Packages/manifest.json` 里用 Git URL 添加：

```json
{
  "dependencies": {
    "com.ember.collision": "https://github.com/NormanYUE/ECS-Collision.git"
  }
}
```

URL 后可以接 `#<tag 或分支名>` 钉版本：接 `#main` 跟生产分支（默认），
接 `#develop` 跟测试分支。不接即为仓库默认分支。

## 拉取依赖包

Collision 1.2.2 依赖 `com.ember.ecs` 1.17.0、`com.ember.core` 2.3.2。

本包依赖两个 Ember 包与三个 Unity 注册表包：

| 依赖 | 来源 | 是否需要显式声明 |
| --- | --- | --- |
| `com.ember.ecs`（框架） | `https://github.com/NormanYUE/Ember-Framework.git` | **是** |
| `com.ember.core` | `https://github.com/NormanYUE/ECS-Core.git` | **是** |
| `com.unity.mathematics` | Unity 注册表 | 否，自动解析 |
| `com.unity.burst` | Unity 注册表 | 否，自动解析 |
| `com.unity.collections` | Unity 注册表 | 否，自动解析 |

**UPM 不解析传递的 Git 依赖。** 包内 `package.json` 里写的是版本号
（如 `"com.ember.core": "2.3.2"`），UPM 会拿这个版本号去注册表找——而这些包不在注册表上，
于是解析失败。因此两个 Ember 依赖必须在 manifest 里显式声明：

```json
{
  "dependencies": {
    "com.ember.ecs": "https://github.com/NormanYUE/Ember-Framework.git",
    "com.ember.core": "https://github.com/NormanYUE/ECS-Core.git",
    "com.ember.collision": "https://github.com/NormanYUE/ECS-Collision.git"
  }
}
```

依赖方向为 `Ember.Collision` → `Ember.Core` → `Ember.Framework`。
UPM 按精确版本解析，三个包要自下而上对齐版本：先更框架，再更 Core，最后更本包，
否则拿不到下层的修复。

要求 Unity 2022.3 或更高版本。

## 为实体添加碰撞

### 1. 注册系统组

```csharp
manager.GetTicker(updateIdx).Register<CollisionSystemGroup>();
```

`CollisionSystemGroup` 把整条碰撞管线封装为一次注册，组内注册顺序即管线顺序
（依赖图再按读写冲突自动分层）：

| 系统 | 职责 |
| --- | --- |
| `CollisionSetupSystem` | 为带 `Collider` 的实体补齐碰撞组件（每实体一生一次） |
| `CollisionBroadphaseSystem` | Morton 编码 + 基数排序 + BVH 构建，产出候选对 |
| `CollisionNarrowphaseSystem` | 候选对求交，写 `ContactManifold` |
| `CollisionContactEventSystem` | 比对上一帧接触状态，产出进入 / 停留 / 离开事件 |

若还需要视锥剔除与空间索引，再叠加框架的空间组（同一 Ticker 内依赖图会按读写冲突自动分层；跨包推荐顺序见下）：

```csharp
manager.GetTicker(updateIdx).Register<SpatialSystemGroup>();
```

三包组合（Ember.Core / Ember.Collision / Ember.Navigation）时，跨包管线的推荐顺序为
`MotionSystemGroup` → `TransformSystemGroup` → `CollisionSystemGroup`（采集 Job 生成 `BoundingVolume`）→
`SpatialSystemGroup` → `PresentationSystemGroup`；导航系统组按 Navigation 手册接入各自 Ticker。

### 2. 挂 `Collider` 与姿态

```csharp
var entity = world.CreateEntity();

world.AddComponent(entity, Collider.Sphere(0.5f));

var l2w = float4x4.TRS(position, rotation, new float3(1f));
world.AddComponent(entity, new LocalToWorld { Value = l2w });
```

`Collider` 提供了全部 7 种形状的工厂方法：

```csharp
Collider.Sphere(radius, center)                        // 3D
Collider.Box(halfExtents, center)                      // 3D 长方体
Collider.Capsule(radius, halfHeight, axis, center)     // 3D 胶囊，axis: 0=X 1=Y 2=Z
Collider.Circle(radius, center)                        // 2D
Collider.Box2D(halfExtents, center)                    // 2D 矩形
Collider.Capsule2D(radius, halfHeight, axis, center)   // 2D 胶囊
Collider.Polygon2D(vertexStart, vertexCount, center)   // 2D 凸多边形，顶点来自顶点池
```

其余组件（`CollisionBody` / `CollisionFilter` / `CollisionState` / `BoundingVolume`）
由 `CollisionSetupSystem` 自动补齐，无需手工登记。挂上 `Collider` 即纳入宽相。

> **`LocalToWorld` 是碰撞的姿态输入。** 碰撞模块只读它，不写它；框架本身也不写它。由谁写入取决于是否启用 `Ember.Core` 的可选变换系统组：
> - 注册了 `TransformSystemGroup`：该组根据 `LocalTransform` 与父子层级写入 `LocalToWorld`（不写 `Disabled` / `Prefab` / `ManualTransform`，`Static` 仍写矩阵），详见 Ember Core 的 Transform 文档。
> - 未注册 `TransformSystemGroup`，或实体带 `ManualTransform` / 由自定义系统维护：使用方负责写入——静态体写一次即可，动态体在每帧移动 / 积分之后写入。
> 采集 Job 的查询要求 `Collider` 与 `LocalToWorld` 同时存在，缺 `LocalToWorld` 的实体不进碰撞管线。

### 3. 可选：过滤层与全局配置

**过滤层**——不挂则自动补 `CollisionFilter.Default`（`BelongsTo = 1`，`CollidesWith` 为全部）：

```csharp
world.AddComponent(entity, CollisionFilter.SingleLayer(2));
// 或完整指定：属于第 2 层，只与第 3 层碰撞
world.AddComponent(entity, new CollisionFilter(belongsTo: 1u << 2, collidesWith: 1u << 3));
```

**全局配置**——不设单例即用 `CollisionConfig.Default`（3D、宽相范围 ±1000、跳过静态-静态）：

```csharp
Entity cfgOwner = world.GetOrCreateSingleton<CollisionConfig>();
ref var config = ref world.GetComponent<CollisionConfig>(cfgOwner);
config = new CollisionConfig
{
    Dimension = CollisionDimension.XZ,                  // XY / XZ / XYZ
    BroadphaseWorldCenter = float3.zero,
    BroadphaseWorldHalfExtent = new float3(200f),
    MaxCandidatePairs = 1 << 20,
    MaxContacts = 1 << 20,
};
```

> 单例一旦创建就会被直接采用（缺单例才回落到 `Default`），
> 所以要创建就把字段写全，或先赋 `CollisionConfig.Default` 再改字段。
> 零值单例的维度是 `XY`、范围为零，碰撞不会正常工作。

`CollisionConfig` 其余字段：`MaxTreeDepth`、`LeafCapacity`、`SolverIterations`、
`ContactSlop`、`PositionCorrectionRate`、`SleepLinearThreshold`、`SleepTimeThreshold`、
`SkipStaticPairs`、`SkipInactivePairs`。

> **`MaxCandidatePairs` 是候选对的"有效上限"**：设为 `<= 0` 时回退 `CollisionConfig.Default.MaxCandidatePairs`；
> 正数配置会被收敛到结构上限 `PairBudgetMath.MaxRepresentablePairs`（`1<<28`，由 BufferStore 单类型总元素上限决定，
> 属结构保护而非物理内存承诺，默认值不受影响）。
> 当帧候选对数超过该上限时，本帧被**保护性拒绝**——不发布候选 / 接触 / 事件，但不会制造假 Exit、
> 保留接触历史，AABB / 光线查询仍可用；下一正常帧自动恢复（见 `IsPublishRejected` 与诊断槽
> `DiagPairCapacityTruncated`）。`MaxContacts` 则只截断当帧发布的流形数量，不影响检测计数与事件。

### 4. 静态体、禁用与运行时开关

```csharp
// 静态体：加 Ember.Core 的 Static 标记。宽相按 Chunk 判定静态归属，
// SkipStaticPairs 打开时静态-静态对直接跳过
world.AddComponent(entity, new Static());

// 整帧移出碰撞：加 Disabled 标记（宽相查询排除该实体）
world.AddComponent(entity, new Disabled());

// 运行时逐帧开关（保留组件，只切活动位）
ref var body = ref world.GetComponent<CollisionBody>(entity);
body.SetActive(false);          // 本帧不参与
bool active  = body.IsActive;
bool enabled = body.IsEnabled;
bool isStatic = body.IsStatic;
```

带 `Prefab` 标记的实体不进碰撞管线。

### 5. 组件与数据结构

| 类型 | 说明 |
| --- | --- |
| `Collider`、`ShapeParams` | 形状本体与参数（半径、半长、轴向、顶点池区间） |
| `BodyPose` | 位置 / 旋转 / 缩放，宽相由 `LocalToWorld` 分解而来 |
| `CollisionBody` | 运行时状态镜像（静态位、启用位、活动位、自身句柄） |
| `ShapeType`、`CollisionDimension`、`CollisionFilter` | 形状种类、维度、层过滤 |
| `CollisionConfig` | 全局配置单例 |
| `ContactManifold`、`ContactPoint` | 接触流形与接触点 |
| `ContactEvent`、`ContactEventPhase`、`PairKey` | 接触事件与 pair 键 |
| `CollisionState` | 每实体接触历史（`HasContact` / `HadContact` / `EnteredContact` / `ExitedContact`） |
| `Aabb`、`CollisionRaycastHit` | 包围盒与射线命中结果 |
| `CollisionBatchQuery`、`CollisionBatchHit`、`CollisionBatchResult`、`CollisionBatchQueryKind`、`CollisionBatchQueryStatus` | 批量空间查询的请求、命中、结果与状态 |

## 消费碰撞

以下入口都是 `World` 上的扩展方法（`CollisionWorldExtensions`），
除 `ShapeQuery` 外都依赖当帧宽相已发布。返回的指针/视图**仅在当前帧内有效**。

### 接触流形

```csharp
if (world.TryGetContacts(out long contactsPtr, out int contactCount))
{
    unsafe
    {
        var manifolds = (ContactManifold*)contactsPtr;
        for (int i = 0; i < contactCount; i++)
        {
            ref readonly ContactManifold m = ref manifolds[i];
            // m.A / m.B 按实体槽位升序规范化，m.Normal 为接触法线
            for (int p = 0; p < m.Count; p++)      // Count ≤ ContactManifold.Capacity（4）
            {
                ContactPoint point = m.GetPoint(p); // Position / Separation
            }
        }
    }
}

int contactCount2 = world.GetContactCount();          // 同上，仅取数量
int pairCount     = world.GetCandidatePairCount();    // 宽相候选对数
```

### 接触事件

```csharp
if (world.TryGetContactEvents(out long eventsPtr, out int eventCount))
{
    unsafe
    {
        var events = (ContactEvent*)eventsPtr;
        for (int i = 0; i < eventCount; i++)
        {
            ref readonly ContactEvent e = ref events[i];
            // e.A / e.B，e.Phase ∈ { ContactEventPhase.Enter, Stay, Exit }
        }
    }
}
```

### AABB 重叠与光线查询

```csharp
using var results = new NativeList<Entity>(Allocator.Temp);
world.OverlapAabb(queryBounds, belongsToMask, ref results);

if (world.RaycastAabb(origin, direction, maxDistance, belongsToMask, out CollisionRaycastHit hit))
{
    // hit.Entity / hit.Distance / hit.Position / hit.Normal
}
```

两者都在当前帧的 LBVH 上遍历，故须在本帧宽相发布之后调用。`belongsToMask` 的层匹配条件为 `(CollisionFilter.BelongsTo & belongsToMask) != 0`，且要求碰撞体已启用、处于活动状态：`0` 不匹配任何层，`~0u` 匹配所有 `BelongsTo != 0` 的层；`BelongsTo == 0` 的实体不会被任何掩码匹配。下节批量查询使用同一规则。

### 批量查询

`world.TryQueryBatch(queries, maxHitsPerQuery, hits, results)`（或 `world.GetCollisionWorld().TryQueryBatch(...)`）一次提交一批请求，在当前帧已发布的碰撞快照（LBVH 与紧凑 body 数组）上并行处理；不重建索引，也不修改碰撞世界。请求用 `CollisionBatchQuery` 静态工厂构造：

| 工厂 | 语义 | 命中字段 |
| --- | --- | --- |
| `OverlapAabb(bounds, belongsToMask, exclude)` | 当前帧宽相 AABB 重叠（宽相语义，不按形状精确求交）；`Dimension` 不参与几何计算（宽相包围盒已按配置维度撑开）；空 `Aabb` 返回 0 条 | `Entity`；其余字段为零 |
| `Nearest(point, belongsToMask, dimension, exclude)` | 在当前帧宽相快照的紧凑 body 数组上全量扫描（不遍历 BVH），按查询点到**碰撞体世界中心**的距离升序取前 K 条。世界中心 = `BodyPose.TransformPoint(Collider.Params.Center)`（`Polygon2D` 取配置的 `Params.Center`，不是顶点 AABB 中心）；距离按 `dimension` 投影（`XY` / `XZ` 忽略法向轴） | `Distance` = 中心距离；`Position` = 世界中心；`Normal` 为零 |
| `Raycast(origin, direction, maxDistance, belongsToMask, dimension, exclude)` | 精确射线：对 AABB 候选逐个调用 `ShapeQuery.Raycast`（支持 `Polygon2D` 顶点池与起点在形状内）；方向无需归一化，内部归一化 | `Distance` = 世界距离（起点在形状内为 0）；`Position` = 命中点；`Normal` = 指向射线来向的单位外法线 |
| `ShapeRange(center, radius, belongsToMask, dimension, exclude)` | 精确球 / 圆范围：对 AABB 候选逐个调用 `ShapeQuery.ClosestPoint`，命中条件为形状表面到查询中心的有符号距离 `<= radius`（外正内负，因此包含完全在球内的形状） | `Distance` = 有符号表面距离（内负外正）；`Position` = 最近点；`Normal` = 最近点到查询中心的单位向量 |

**输入与输出。** `queries`、`results` 长度均为 N，`results[i]` 对应 `queries[i]`；`hits` 长度至少为 `N * maxHitsPerQuery`。请求 i 的结果写入 `hits` 的切片 `[i * maxHitsPerQuery, i * maxHitsPerQuery + results[i].Count)`，切片容量为 `results[i].Capacity`（等于 `maxHitsPerQuery`）；只读取前 `Count` 条。

**排序与截断。** `Nearest` / `Raycast` / `ShapeRange` 按 `Distance` 升序、等距按 `Entity.Index` 再 `Entity.Version` 升序，只保留最优的 `maxHitsPerQuery` 条，只要有匹配未被写出就置 `Truncated = true`。`OverlapAabb` 不排序，保留 LBVH 遍历顺序中前 `maxHitsPerQuery` 条，遍历中再遇到匹配即置 `Truncated = true`。`maxHitsPerQuery == 0` 时不访问快照：合法请求返回 `Ok`、`Count = 0`、`Truncated = false`。

**过滤与排除。** 四种查询都只考虑已启用且活动的碰撞体；层匹配为 `(CollisionFilter.BelongsTo & belongsToMask) != 0`：`0` 不匹配任何层，`~0u` 匹配所有 `BelongsTo != 0` 的层。`exclude` 按完整 `Entity`（Index + Version）比较，默认值或 `Entity.Null` 不排除任何实体。

**参数校验、状态与就绪语义。**

- 请求合法性：`Dimension` 必须是 `XY` / `XZ` / `XYZ`（`OverlapAabb` 也会校验，但几何上只使用宽相包围盒）；`OverlapAabb` 的包围盒不得含 NaN（空盒即任一轴 `Min > Max` 返回 0 条）；`Nearest` 要求有限查询点；`Raycast` 要求有限起点、方向长度平方 `> 1e-12`、有限的 `maxDistance >= 0`；`ShapeRange` 要求有限中心和有限 `radius >= 0`。建议始终用静态工厂构造。
- 批次数组形状错误直接抛异常：三个数组必须已创建，`results.Length == queries.Length`，`hits.Length >= (long)queries.Length * maxHitsPerQuery`；`maxHitsPerQuery < 0` 抛 `ArgumentOutOfRangeException`。这些检查先于空批次与未就绪判断。
- 单个请求非法时只影响自身：`Status = InvalidParameter`、`Count = 0`，同批其他请求照常执行；`StackOverflow` 同样返回 `Count = 0`，不交付部分结果。
- 碰撞世界尚未就绪（未注册碰撞系统组 / 首帧尚未运行 / 当前帧宽相未发布）时返回 `false`，并把每个结果置为 `QueryNotReady`、`Count = 0`，不写 `hits`。`queries` 为空时在通过长度校验后直接返回 `true`。返回 `true` 表示批次已执行，逐请求结果仍须检查 `Status`。

**时间与并发。** 查询读取调用时的当前帧碰撞快照（宽相发布的索引与紧凑 body 数据、`Polygon2D` 顶点池），不建树、不修改碰撞世界；各请求写入互不相交的命中切片。`TryQueryBatch` 在主线程调度一个批量 Job 并立即 `Complete()` 后返回——没有返回的 `JobHandle`，返回时结果已写完；结果只对应当次调用的当前帧快照，不要当作跨帧数据复用，也不得在调用期间从其他线程修改碰撞世界或排空 / 重建缓冲。请在宽相发布之后调用。

```csharp
using Ember.Collision;
using Unity.Collections;

const int maxHitsPerQuery = 4;
var queries = new NativeArray<CollisionBatchQuery>(2, Allocator.TempJob);
var hits = new NativeArray<CollisionBatchHit>(2 * maxHitsPerQuery, Allocator.TempJob);
var results = new NativeArray<CollisionBatchResult>(2, Allocator.TempJob);
try
{
    queries[0] = CollisionBatchQuery.Nearest(playerPosition, ~0u, CollisionDimension.XZ);
    queries[1] = CollisionBatchQuery.ShapeRange(blastCenter, 3f, 1u << 2, CollisionDimension.XYZ, playerEntity);

    if (world.TryQueryBatch(queries, maxHitsPerQuery, hits, results))
    {
        for (int q = 0; q < queries.Length; q++)
        {
            if (results[q].Status != CollisionBatchQueryStatus.Ok)
                continue;

            int offset = q * maxHitsPerQuery;
            for (int i = 0; i < results[q].Count; i++)
            {
                CollisionBatchHit hit = hits[offset + i];
                // hit.Entity / hit.Distance / hit.Position / hit.Normal
            }
        }
    }
}
finally
{
    queries.Dispose();
    hits.Dispose();
    results.Dispose();
}
```

示例每次调用分配 `TempJob` 数组并在 `finally` 中释放；热路径建议在初始化时分配一次 `Allocator.Persistent` 数组长期复用，销毁时统一释放。`TryQueryBatch` 是同步调用，返回时结果已写入，不需要再等待。

### 形状扫掠（SphereCast / CircleCast）

`CollisionBatchQuery.SphereCast`（三维）/ `CollisionBatchQuery.CircleCast`（XY / XZ 平面）描述半径 `radius` 的球/圆从 `origin` 沿 `direction`（活动平面内归一化）移动 `maxDistance` 行程，与当前帧静态快照（LBVH 与紧凑 body 数组，宽相发布后）中的碰撞体求**首次接触**：`Distance` 为中心行程（初始重叠为 0），`Position` 为目标表面接触点，`Normal` 为外法线。仍经 `TryQueryBatch` 提交；命中按首次接触距离升序、等距按 `Entity.Index` / `Version` 升序，超出 `maxHitsPerQuery` 的匹配置 `Truncated`。

- **端点**：`maxDistance = 0` 合法——仅「初始重叠」命中（Distance = 0）；否则扫掠行程为 `[0, maxDistance]`，含端点。
- **维度**：`SphereCast` 仅 XYZ；`CircleCast` 仅 XY / XZ；传其余维度时该请求 `InvalidParameter`，不影响同批其他请求。
- **宽相与窄相**：宽相用线段端点包围盒各侧膨胀 `radius`（无效轴按维度撑开）做保守过滤；窄相由 `CollisionCastMath.Cast` 精确求解——膨胀盒不直接算命中，斜角擦边 / 端点 / 相切 / 零半径均由精确判定（重叠 ⇔ 有符号距离 ≤ radius）处理。
- **过滤**：层掩码 `((BelongsTo & belongsToMask) != 0)`、`exclude` 按完整 Entity（Index + Version）排除、仅启用且活动的碰撞体——与其他批量请求一致。
- **快照与生命周期**：读取当帧已发布快照，不建树、不改碰撞世界；未发布时返回 false 并置 `QueryNotReady`；结果仅在调用帧内有效，勿跨帧缓存。

```csharp
using Ember.Collision;
using Unity.Collections;

var queries = new NativeArray<CollisionBatchQuery>(1, Allocator.TempJob);
var hits = new NativeArray<CollisionBatchHit>(4, Allocator.TempJob);
var results = new NativeArray<CollisionBatchResult>(1, Allocator.TempJob);
try
{
    queries[0] = CollisionBatchQuery.SphereCast(
        origin: sphereCenter,      // 扫掠起点（球初始中心）
        radius: 0.5f,
        direction: moveDirection, // 内部归一化（XYZ）
        maxDistance: 10f,
        belongsToMask: ~0u);

    if (world.TryQueryBatch(queries, 4, hits, results))
    {
        // results[0].Status == Ok；hits[0..Count) 为按首次接触距离排序的命中
        // hit.Distance = 中心行程（初始重叠为 0）；hit.Position = 目标表面接触点；hit.Normal = 外法线
    }
}
finally
{
    queries.Dispose();
    hits.Dispose();
    results.Dispose();
}
```

### 按实体接触查询（CollisionContactIndex）

`CollisionContactIndex` 是可选的**按实体**接触索引：`Rebuild` 把当帧已发布的流形安全复制进自有 native 容器并建立双向实体索引（不持有 world 原始指针）；默认是零 native 分配的值类型，查询安全返回空。O(n) 建表，单实体查询 O(degree)。

- `GetContacts(Entity, ref NativeList<ContactManifold>)`：把该实体的全部接触流形按原始发布顺序追加到列表（调用方所有；需要替换语义先 `Clear()`）。
- `GetContactCount(Entity)` / `IsTouching(Entity a, Entity b)`：接触数 / 对称触及判定（完整 Index + Version 相等才匹配）。
- `Status`：`NotReady`（宽相未发布）、`PublishRejected`（候选预算超限时本帧发布被保护性拒绝——索引已清空、不保留陈旧数据）、`Incomplete`（已发布流形数少于检测数——MaxContacts 截断等**部分发布**，绝不冒充全量）、`ValidEmpty`（就绪且无接触）、`Complete`（完整发布）。
- `Version`：每次 `Rebuild` 加一，供调用方检测旧代失效。
- **生命周期**：值类型——单实例持有，每帧需要时 `Rebuild`，用完 `Dispose`（释放 native 容器并标记失效，之后查询安全返回空）；拷贝会共享 native 句柄，勿拷贝长期持有。
- **性能注意**：在既有按实体查询与跨 `Rebuild` 容量复用基础上，每份流形快照仅保留一份、实体分区只保存下标，压缩重复查表与复制。调用方持有单个索引实例，每帧按需 `Rebuild`，不再使用时 `Dispose` 释放其自有 native 容器；`GetContacts` 输出列表同样由调用方释放。

```csharp
using Ember.Collision;
using Unity.Collections;

var index = new CollisionContactIndex();
try
{
    index.Rebuild(world);   // 每帧需要按实体接触时重建
    if (index.Status == CollisionContactIndexStatus.Complete ||
        index.Status == CollisionContactIndexStatus.Incomplete)
    {
        var manifolds = new NativeList<ContactManifold>(Allocator.Temp);
        try
        {
            if (index.GetContacts(entity, ref manifolds))
            {
                // manifolds：该实体按原始发布顺序的接触流形
            }
        }
        finally { manifolds.Dispose(); }
    }
}
finally { index.Dispose(); }
```

### 几何查询与快照

`ShapeQuery` 提供 shape → point 最近点查询与射线查询两组接口，均为 Burst 兼容纯静态函数，
不依赖 `World`，可在 Job 里用于预测、瞄准与编辑器工具。

```csharp
// shape → point 最近点 / 有符号距离（外正内负），覆盖全部 7 种形状
float d = ShapeQuery.ClosestPoint(collider, pose, dimension, point,
    out float3 closest, out float3 normal);
// Polygon2D 传顶点池重载
float d2 = ShapeQuery.ClosestPoint(collider, pose, dimension, point,
    vertexPoolPtr, vertexPoolLength, out closest, out normal);

// 射线 vs 单个形状：返回沿射线的距离、世界命中点、指向来向的单位外法线
// direction 无需归一化；起点在形状内 / 表面上时 distance = 0
bool hit = ShapeQuery.Raycast(collider, pose, dimension, origin, direction, maxDistance,
    out float distance, out float3 point, out float3 normal);
// Polygon2D 传顶点池重载
bool hit2 = ShapeQuery.Raycast(collider, pose, dimension, origin, direction, maxDistance,
    vertexPoolPtr, vertexPoolLength, out distance, out point, out normal);

// Polygon2D 的顶点池：初始化时追加一次，返回起始下标
int start = world.AppendVertices(new[] { v0, v1, v2, v3 });
world.AddComponent(entity, Collider.Polygon2D(start, 4));
```

> 顶点池随 `World` 生命周期增长，`ShapeParams.VertexStart` 是对它的下标。
> 只在初始化 / 建体时追加，不要每帧追加。

body 快照（运行时烘焙输入）：仅宽相发布后有效，只读、不可跨帧缓存。

```csharp
var view = world.GetCollisionWorld();
if (view.IsQueryReady)
{
    unsafe
    {
        var poses      = (BodyPose*)view.BodyPosesPtr;        // 长度 = view.BodyCount
        var colliders  = (Collider*)view.BodyCollidersPtr;
        var filters    = (CollisionFilter*)view.BodyFiltersPtr;
        var flags      = (byte*)view.BodyFlagsPtr;            // 含 Static 位
        var vertexPool = (float3*)view.VertexPoolPtr;         // Polygon2D 顶点，长度 = view.VertexCount
    }
}
```

快照访问器在 `IsQueryReady == false` 时抛 `InvalidOperationException`。

> 快照与两个查询入口返回**裸指针**，不是 `NativeArray`。由裸内存构造的
> `NativeArray` 其安全句柄是 `default`（`ConvertExistingDataToNativeArray` 不设
> `m_Safety`），作为 Job 容器字段会被调度期校验拒绝，在主线程索引会解引用空句柄
> 节点。裸指针没有这个问题，也与框架 chunk job 的既有形态一致。
> 元素个数分别由 `view.BodyCount` / `view.VertexCount` / 查询方法的 `out count` 给出。
> 消费方程序集需要开启 `unsafe`。

### 内存与生命周期

- 碰撞 scratch 全部由 `World` 托管，**无需 `Dispose`**，随 `World.Dispose()` 自动释放。
- 视图与指针**只在当帧有效**：任何 buffer 扩容都会搬移内存，请勿跨结构变更持有引用。
- `CollisionWorldView` 另提供容量预分配与诊断计数（`EnsureCapacity`、`OverflowCount` 等），
  用于在业务侧提前扩容、或排查「容量不足导致部分碰撞被丢弃」。
