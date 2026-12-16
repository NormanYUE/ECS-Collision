# Ember Collision Manual

[中文](README.md)

Collision package for the Ember ECS framework. The broadphase builds a Burst-compiled
BVH over Morton-coded radix-sorted bounds, the narrowphase produces contact manifolds,
and all data lives in World-managed buffers released with `World.Dispose()`.

- **2D / 3D unified**: the dimension comes from `CollisionConfig.Dimension`, with no
  separate code paths
- **7 shapes**: Sphere / Box / Capsule / Circle / Box2D / Capsule2D / Polygon2D
- **Zero allocation on hot paths**: broadphase, narrowphase and contact events run
  entirely in Burst jobs, with scratch memory owned by the World

## Getting the package

Add it to your project's `Packages/manifest.json` as a Git URL:

```json
{
  "dependencies": {
    "com.ember.collision": "https://github.com/NormanYUE/ECS-Collision.git"
  }
}
```

Append `#<tag-or-branch>` to pin a revision: `#main` tracks the production branch (the
default), `#develop` tracks the test branch. Omitting it follows the repository's default
branch.

## Getting the dependencies

Collision 1.2.2 depends on `com.ember.ecs` 1.17.0, `com.ember.core` 2.3.2.

This package depends on two Ember packages and three Unity registry packages:

| Dependency | Source | Declare explicitly? |
| --- | --- | --- |
| `com.ember.ecs` (framework) | `https://github.com/NormanYUE/Ember-Framework.git` | **Yes** |
| `com.ember.core` | `https://github.com/NormanYUE/ECS-Core.git` | **Yes** |
| `com.unity.mathematics` | Unity registry | No, resolved automatically |
| `com.unity.burst` | Unity registry | No, resolved automatically |
| `com.unity.collections` | Unity registry | No, resolved automatically |

**UPM does not resolve transitive Git dependencies.** The package's own `package.json`
declares version strings (such as `"com.ember.core": "2.3.2"`), and UPM looks those up in
the registry — where these packages do not exist — so resolution fails. Both Ember
dependencies must therefore be declared in your manifest:

```json
{
  "dependencies": {
    "com.ember.ecs": "https://github.com/NormanYUE/Ember-Framework.git",
    "com.ember.core": "https://github.com/NormanYUE/ECS-Core.git",
    "com.ember.collision": "https://github.com/NormanYUE/ECS-Collision.git"
  }
}
```

The dependency direction is `Ember.Collision` → `Ember.Core` → `Ember.Framework`.
UPM resolves exact versions, so align them bottom-up: update the framework first, then
Core, then this package — otherwise you will not pick up fixes from the layer below.

Requires Unity 2022.3 or newer.

## Adding collision to an entity

### 1. Register the system group

```csharp
manager.GetTicker(updateIdx).Register<CollisionSystemGroup>();
```

`CollisionSystemGroup` registers the whole collision pipeline in one call; the
registration order inside the group is the pipeline order (the dependency graph then
layers systems by read/write conflicts):

| System | Responsibility |
| --- | --- |
| `CollisionSetupSystem` | Fills in the collision components for entities carrying `Collider` (once per entity) |
| `CollisionBroadphaseSystem` | Morton encoding, radix sort and BVH build; emits candidate pairs |
| `CollisionNarrowphaseSystem` | Tests candidate pairs and writes `ContactManifold` |
| `CollisionContactEventSystem` | Diffs contact state against the previous frame; emits enter / stay / exit events |

If you also want frustum culling and the spatial index, register the framework's spatial
group as well (within one ticker the dependency graph layers read/write conflicts automatically;
see the recommended cross-package order below):

```csharp
manager.GetTicker(updateIdx).Register<SpatialSystemGroup>();
```

When combining Ember.Core / Ember.Collision / Ember.Navigation, the recommended cross-package pipeline order is
`MotionSystemGroup` → `TransformSystemGroup` → `CollisionSystemGroup` (its gather job generates `BoundingVolume`) →
`SpatialSystemGroup` → `PresentationSystemGroup`; wire the Navigation system groups on their tickers per the Navigation manual.

### 2. Attach `Collider` and a pose

```csharp
var entity = world.CreateEntity();

world.AddComponent(entity, Collider.Sphere(0.5f));

var l2w = float4x4.TRS(position, rotation, new float3(1f));
world.AddComponent(entity, new LocalToWorld { Value = l2w });
```

`Collider` exposes factory methods for all 7 shapes:

```csharp
Collider.Sphere(radius, center)                        // 3D
Collider.Box(halfExtents, center)                      // 3D box
Collider.Capsule(radius, halfHeight, axis, center)     // 3D capsule, axis: 0=X 1=Y 2=Z
Collider.Circle(radius, center)                        // 2D
Collider.Box2D(halfExtents, center)                    // 2D box
Collider.Capsule2D(radius, halfHeight, axis, center)   // 2D capsule
Collider.Polygon2D(vertexStart, vertexCount, center)   // 2D convex polygon, vertices from the vertex pool
```

The remaining components (`CollisionBody` / `CollisionFilter` / `CollisionState` /
`BoundingVolume`) are filled in by `CollisionSetupSystem` — no manual registration.
Adding `Collider` is all it takes to enter the broadphase.

> **`LocalToWorld` is the collision pose input.** The collision module only reads it,
> and the framework itself does not write it. Who writes it depends on whether you enable
> `Ember.Core`'s optional transform system group:
> - With `TransformSystemGroup` registered, that group writes `LocalToWorld` from `LocalTransform` and the parent hierarchy (it skips `Disabled` / `Prefab` / `ManualTransform` entities and still writes `Static` entities). See the Transform section of the Ember Core manual for details.
> - Without `TransformSystemGroup`, or for entities tagged `ManualTransform` / maintained by your own system, the caller owns the write: once for static bodies, and once per frame after moving / integrating for dynamic bodies.
> The gather job's query requires `Collider` and `LocalToWorld` together, so an entity without `LocalToWorld` never enters the collision pipeline.

### 3. Optional: filters and global configuration

**Filters** — without one, `CollisionFilter.Default` is filled in
(`BelongsTo = 1`, `CollidesWith` = everything):

```csharp
world.AddComponent(entity, CollisionFilter.SingleLayer(2));
// Or fully specified: belongs to layer 2, collides only with layer 3
world.AddComponent(entity, new CollisionFilter(belongsTo: 1u << 2, collidesWith: 1u << 3));
```

**Global configuration** — without the singleton, `CollisionConfig.Default` applies
(3D, broadphase range ±1000, static-static pairs skipped):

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

> Once the singleton exists it is used as-is (the `Default` fallback only applies when
> the singleton is absent), so fill in every field you care about — or assign
> `CollisionConfig.Default` first and then tweak. A zero-valued singleton means the `XY`
> dimension and a zero-sized range, and collision will not work.

Remaining `CollisionConfig` fields: `MaxTreeDepth`, `LeafCapacity`, `SolverIterations`,
`ContactSlop`, `PositionCorrectionRate`, `SleepLinearThreshold`, `SleepTimeThreshold`,
`SkipStaticPairs`, `SkipInactivePairs`.

> **`MaxCandidatePairs` is the effective cap on candidate pairs**: a value `<= 0` falls back to
> `CollisionConfig.Default.MaxCandidatePairs`; a positive value is clamped to the structural cap
> `PairBudgetMath.MaxRepresentablePairs` (`1<<28`, derived from BufferStore's per-type total-element limit —
> a structural guard, not a physical-memory promise; the default is unaffected).
> When a frame's candidate-pair count exceeds the cap, the
> frame is **protectively rejected** — no candidates / contacts / events are published, but no spurious
> Exit is manufactured, contact history is preserved, and AABB / ray queries still work; the next normal
> frame recovers automatically (see `IsPublishRejected` and the `DiagPairCapacityTruncated` diagnostic
> slot). `MaxContacts`, by contrast, only truncates the number of manifolds published for the frame and
> does not affect the detected count or events.

### 4. Static bodies, disabled entities and runtime toggles

```csharp
// Static body: add Ember.Core's Static tag. The broadphase decides static membership
// per chunk; with SkipStaticPairs on, static-static pairs are skipped outright
world.AddComponent(entity, new Static());

// Out of collision for the frame: add the Disabled tag (excluded by the broadphase query)
world.AddComponent(entity, new Disabled());

// Runtime per-frame toggle (keeps the components, flips the active bit only)
ref var body = ref world.GetComponent<CollisionBody>(entity);
body.SetActive(false);          // does not participate this frame
bool active   = body.IsActive;
bool enabled  = body.IsEnabled;
bool isStatic = body.IsStatic;
```

Entities carrying the `Prefab` tag never enter the collision pipeline.

### 5. Components and data structures

| Type | Description |
| --- | --- |
| `Collider`, `ShapeParams` | Shape body and parameters (radius, half extents, axis, vertex-pool range) |
| `BodyPose` | Position / rotation / scale, decomposed from `LocalToWorld` by the broadphase |
| `CollisionBody` | Runtime state mirror (static bit, enabled bit, active bit, self handle) |
| `ShapeType`, `CollisionDimension`, `CollisionFilter` | Shape kinds, dimensionality, layer filtering |
| `CollisionConfig` | Global configuration singleton |
| `ContactManifold`, `ContactPoint` | Contact manifold and contact points |
| `ContactEvent`, `ContactEventPhase`, `PairKey` | Contact events and pair keys |
| `CollisionState` | Per-entity contact history (`HasContact` / `HadContact` / `EnteredContact` / `ExitedContact`) |
| `Aabb`, `CollisionRaycastHit` | Bounds and ray hit results |
| `CollisionBatchQuery`, `CollisionBatchHit`, `CollisionBatchResult`, `CollisionBatchQueryKind`, `CollisionBatchQueryStatus` | Batch spatial-query requests, hits, results and status |

## Consuming collision

All entry points below are extension methods on `World` (`CollisionWorldExtensions`).
Except for `ShapeQuery`, they require the current frame's broadphase results to be
published. Returned pointers/views are **valid for the current frame only**.

### Contact manifolds

```csharp
if (world.TryGetContacts(out long contactsPtr, out int contactCount))
{
    unsafe
    {
        var manifolds = (ContactManifold*)contactsPtr;
        for (int i = 0; i < contactCount; i++)
        {
            ref readonly ContactManifold m = ref manifolds[i];
            // m.A / m.B are normalized to ascending entity slots; m.Normal is the contact normal
            for (int p = 0; p < m.Count; p++)      // Count <= ContactManifold.Capacity (4)
            {
                ContactPoint point = m.GetPoint(p); // Position / Separation
            }
        }
    }
}

int contactCount2 = world.GetContactCount();          // same count, without the data
int pairCount     = world.GetCandidatePairCount();    // broadphase candidate pairs
```

### Contact events

```csharp
if (world.TryGetContactEvents(out long eventsPtr, out int eventCount))
{
    unsafe
    {
        var events = (ContactEvent*)eventsPtr;
        for (int i = 0; i < eventCount; i++)
        {
            ref readonly ContactEvent e = ref events[i];
            // e.A / e.B, e.Phase in { ContactEventPhase.Enter, Stay, Exit }
        }
    }
}
```

### AABB overlap and ray queries

```csharp
using var results = new NativeList<Entity>(Allocator.Temp);
world.OverlapAabb(queryBounds, belongsToMask, ref results);

if (world.RaycastAabb(origin, direction, maxDistance, belongsToMask, out CollisionRaycastHit hit))
{
    // hit.Entity / hit.Distance / hit.Position / hit.Normal
}
```

Both traverse the current frame's LBVH, so call them after the broadphase has published
this frame. `belongsToMask` matches when `(CollisionFilter.BelongsTo & belongsToMask) != 0` and requires the body to be enabled and active: `0` matches no layer, `~0u` matches every layer with `BelongsTo != 0`, and an entity with `BelongsTo == 0` is matched by no mask. Batch queries below use the same rule.

### Batch queries

`world.TryQueryBatch(queries, maxHitsPerQuery, hits, results)` (or `world.GetCollisionWorld().TryQueryBatch(...)`) submits a batch of requests and processes them in parallel against the current frame's published collision snapshot (LBVH and compact body array). It does not rebuild the index or mutate the collision world. Build requests with the `CollisionBatchQuery` static factories:

| Factory | Semantics | Hit fields |
| --- | --- | --- |
| `OverlapAabb(bounds, belongsToMask, exclude)` | Current-frame broadphase AABB overlap (broadphase semantics, not exact shape intersection); `Dimension` is not used geometrically because broadphase bounds are already inflated for the configured dimension; an empty `Aabb` yields 0 hits | `Entity`; other fields zero |
| `Nearest(point, belongsToMask, dimension, exclude)` | Full scan over the compact body array in the current frame's broadphase snapshot (no BVH traversal); top K by distance from the query point to the **collider world center**, ascending. World center = `BodyPose.TransformPoint(Collider.Params.Center)` (`Polygon2D` uses its configured `Params.Center`, not the vertex AABB center); distance is projected by `dimension` (`XY` / `XZ` ignore the normal axis) | `Distance` = center distance; `Position` = world center; `Normal` = zero |
| `Raycast(origin, direction, maxDistance, belongsToMask, dimension, exclude)` | Exact ray: calls `ShapeQuery.Raycast` for each AABB candidate (supports the `Polygon2D` vertex pool and origins inside shapes); `direction` need not be normalized (normalized internally) | `Distance` = world distance (0 if the origin is inside the shape); `Position` = hit point; `Normal` = unit outward normal pointing back toward the ray origin |
| `ShapeRange(center, radius, belongsToMask, dimension, exclude)` | Exact sphere / circle range: calls `ShapeQuery.ClosestPoint` for each AABB candidate; a shape hits when signed surface distance from the query center `<= radius` (positive outside, negative inside, so shapes fully inside the sphere are included) | `Distance` = signed surface distance (negative inside, positive outside); `Position` = closest point; `Normal` = unit vector from the closest point to the query center |

**Input and output.** `queries` and `results` have length N, and `results[i]` corresponds to `queries[i]`. `hits` has length at least `N * maxHitsPerQuery`. Request i writes into the hit slice `[i * maxHitsPerQuery, i * maxHitsPerQuery + results[i].Count)` whose capacity is `results[i].Capacity` (= `maxHitsPerQuery`); read only the first `Count` entries.

**Sorting and truncation.** `Nearest` / `Raycast` / `ShapeRange` sort by ascending `Distance`, breaking ties by ascending `Entity.Index` then `Entity.Version`, and keep the best `maxHitsPerQuery` entries; `Truncated = true` whenever matching hits are not written. `OverlapAabb` is unsorted, keeps the first `maxHitsPerQuery` matches in LBVH traversal order, and sets `Truncated = true` when another match is met during traversal. With `maxHitsPerQuery == 0` no snapshot access or traversal runs: valid requests return `Ok` with `Count = 0` and `Truncated = false`.

**Filtering and exclusion.** All four kinds consider only enabled, active bodies. Layer matching is `(CollisionFilter.BelongsTo & belongsToMask) != 0`: `0` matches no layer, and `~0u` matches every layer with `BelongsTo != 0`. `exclude` compares the full `Entity` (Index + Version); the default value or `Entity.Null` excludes nothing.

**Validation, status and readiness.**

- Per-request validity: `Dimension` must be `XY`, `XZ` or `XYZ` (`OverlapAabb` validates it too, though geometrically it only uses the broadphase bounds); `OverlapAabb` bounds must not contain NaN (empty bounds, i.e. `Min > Max` on any axis, return 0 hits); `Nearest` requires a finite point; `Raycast` requires a finite origin, direction length squared `> 1e-12` and finite `maxDistance >= 0`; `ShapeRange` requires a finite center and finite `radius >= 0`. Prefer constructing requests through the factories.
- Malformed batch arrays throw: all three arrays must be created, `results.Length == queries.Length`, and `hits.Length >= (long)queries.Length * maxHitsPerQuery`; `maxHitsPerQuery < 0` throws `ArgumentOutOfRangeException`. These checks run before the empty-batch and not-ready paths.
- An invalid request affects only itself: `Status = InvalidParameter`, `Count = 0`, while other requests still run; `StackOverflow` likewise returns `Count = 0` with no partial result.
- When the collision world is not ready (collision system group not registered, first frame not run, or this frame's broadphase has not published), the call returns `false` and marks every result `QueryNotReady` with `Count = 0` without writing `hits`. An empty `queries` array returns `true` after the length checks. A `true` return means the batch ran; still check each request's `Status`.

**Timing and concurrency.** Queries read the current-frame collision snapshot at call time (the published index and compact body data, plus the `Polygon2D` vertex pool) without building a tree or modifying the collision world; requests write disjoint hit slices. `TryQueryBatch` schedules one batch job on the main thread and calls `Complete()` before returning — there is no returned `JobHandle`, and results are ready when it returns. Results reflect the current-frame snapshot of that call only — do not reuse them as cross-frame data, and do not mutate the collision world or drain / rebuild collision buffers from other threads during the call. Call it after the broadphase has published.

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

The example allocates `TempJob` arrays per call and disposes them in `finally`; on hot paths, prefer allocating `Allocator.Persistent` arrays once and reusing them, then disposing them on teardown. `TryQueryBatch` is synchronous — results are written when it returns, so there is nothing else to wait for.

### Shape casts (SphereCast / CircleCast)

`CollisionBatchQuery.SphereCast` (3D) / `CollisionBatchQuery.CircleCast` (XY / XZ plane) describe a sphere/circle of radius `radius` sweeping from `origin` along `direction` (normalized in the active plane) for `maxDistance` travel, finding the **first contact** against colliders on the current frame's static snapshot (LBVH and compact body arrays, published after broadphase): `Distance` is the center travel (initial overlap is 0), `Position` is the target-surface contact point, `Normal` is the outward normal. Still submitted via `TryQueryBatch`; hits sort by first-contact distance ascending, ties by `Entity.Index` / `Version` ascending, `Truncated` set when matches exceed `maxHitsPerQuery`.

- **Endpoints**: `maxDistance = 0` is legal — only "initial overlap" hits are returned (Distance = 0); otherwise the sweep travel is `[0, maxDistance]`, endpoints included.
- **Dimensions**: `SphereCast` is XYZ only; `CircleCast` is XY / XZ only; passing the other dimension makes that request `InvalidParameter` without affecting the rest of the batch.
- **Broadphase / narrowphase**: the broadphase conservatively filters with the segment-endpoint AABB inflated by `radius` per side (inactive axis expanded by dimension); the narrowphase is solved exactly by `CollisionCastMath.Cast` — an inflated box never counts as a hit; diagonal grazing, endpoints, tangency, and zero radius are all handled by the exact predicate (overlap ⇔ signed distance ≤ radius).
- **Filters**: layer mask `((BelongsTo & belongsToMask) != 0)`, `exclude` compares the full Entity (Index + Version), only enabled and active colliders considered — same as other batch requests.
- **Snapshot & lifetime**: reads the current frame's published snapshot, does not build a tree, does not modify the collision world; returns false and marks `QueryNotReady` when not published; results are valid only within the calling frame — do not cache across frames.

```csharp
using Ember.Collision;
using Unity.Collections;

var queries = new NativeArray<CollisionBatchQuery>(1, Allocator.TempJob);
var hits = new NativeArray<CollisionBatchHit>(4, Allocator.TempJob);
var results = new NativeArray<CollisionBatchResult>(1, Allocator.TempJob);
try
{
    queries[0] = CollisionBatchQuery.SphereCast(
        origin: sphereCenter,      // sweep start (initial sphere center)
        radius: 0.5f,
        direction: moveDirection, // normalized internally (XYZ)
        maxDistance: 10f,
        belongsToMask: ~0u);

    if (world.TryQueryBatch(queries, 4, hits, results))
    {
        // results[0].Status == Ok; hits[0..Count) sorted by first-contact distance
        // hit.Distance = center travel (0 for initial overlap); hit.Position = target-surface contact point; hit.Normal = outward normal
    }
}
finally
{
    queries.Dispose();
    hits.Dispose();
    results.Dispose();
}
```

### Per-entity contact queries (CollisionContactIndex)

`CollisionContactIndex` is an optional **per-entity** contact index: `Rebuild` safely copies the current frame's published manifolds into its own native containers and builds a bidirectional entity index (never holds world raw pointers); by default it is a value type with zero native allocations and queries safely return empty. O(n) build, O(degree) per entity.

- `GetContacts(Entity, ref NativeList<ContactManifold>)`: appends all contact manifolds for that entity in original publish order (caller-owned list; `Clear()` first for replace semantics).
- `GetContactCount(Entity)` / `IsTouching(Entity a, Entity b)`: contact count / symmetric touching test (full Index + Version match, either orientation).
- `Status`: `NotReady` (broadphase not published), `PublishRejected` (this frame's publish protectively rejected — candidate budget exceeded; index cleared, no stale data), `Incomplete` (published manifold count below detected count — partial publish such as MaxContacts truncation; never treat as complete), `ValidEmpty` (ready, no contacts), `Complete` (fully published).
- `Version`: increments per `Rebuild` — lets callers detect stale generations.
- **Lifetime**: value type — hold a single instance, `Rebuild` each frame it is needed, `Dispose` when done (releases native containers and invalidates; later queries safely return empty); copies share native handles — do not copy and hold long-term.
- **Performance note**: building on the existing per-entity queries and capacity reuse across `Rebuild`, each manifold snapshot is retained once and entity partitions store only indices, reducing duplicate lookups and copies. The caller owns a single index instance: `Rebuild` as needed, `Dispose` when no longer used to release its owned native containers, and dispose `GetContacts` output lists as well.

```csharp
using Ember.Collision;
using Unity.Collections;

var index = new CollisionContactIndex();
try
{
    index.Rebuild(world);   // rebuild each frame when per-entity contacts are needed
    if (index.Status == CollisionContactIndexStatus.Complete ||
        index.Status == CollisionContactIndexStatus.Incomplete)
    {
        var manifolds = new NativeList<ContactManifold>(Allocator.Temp);
        try
        {
            if (index.GetContacts(entity, ref manifolds))
            {
                // manifolds: contact manifolds for this entity in original publish order
            }
        }
        finally { manifolds.Dispose(); }
    }
}
finally { index.Dispose(); }
```

### Geometry queries and snapshot

`ShapeQuery` offers two groups of Burst-compatible pure static functions: shape → point
closest-point queries, and ray queries. They do not depend on a `World`, so they are
usable inside jobs for prediction, aiming and editor tooling.

```csharp
// shape -> point closest point / signed distance (positive outside, negative inside),
// covering all 7 shapes
float d = ShapeQuery.ClosestPoint(collider, pose, dimension, point,
    out float3 closest, out float3 normal);
// Polygon2D requires the vertex-pool overload
float d2 = ShapeQuery.ClosestPoint(collider, pose, dimension, point,
    vertexPoolPtr, vertexPoolLength, out closest, out normal);

// ray vs a single shape: distance along the ray, world hit point, unit outward
// normal pointing back at the ray. direction need not be normalized; an origin
// inside or on the shape reports distance = 0
bool hit = ShapeQuery.Raycast(collider, pose, dimension, origin, direction, maxDistance,
    out float distance, out float3 point, out float3 normal);
// Polygon2D requires the vertex-pool overload
bool hit2 = ShapeQuery.Raycast(collider, pose, dimension, origin, direction, maxDistance,
    vertexPoolPtr, vertexPoolLength, out distance, out point, out normal);

// Polygon2D vertex pool: append once at initialization, returns the start index
int start = world.AppendVertices(new[] { v0, v1, v2, v3 });
world.AddComponent(entity, Collider.Polygon2D(start, 4));
```

> The vertex pool grows for the lifetime of the `World`, and
> `ShapeParams.VertexStart` is an index into it. Append during initialization / body
> creation only — never per frame.

Body snapshot (runtime bake input): valid only after the broadphase has published;
read-only, must not be cached across frames.

```csharp
var view = world.GetCollisionWorld();
if (view.IsQueryReady)
{
    unsafe
    {
        var poses      = (BodyPose*)view.BodyPosesPtr;        // length == view.BodyCount
        var colliders  = (Collider*)view.BodyCollidersPtr;
        var filters    = (CollisionFilter*)view.BodyFiltersPtr;
        var flags      = (byte*)view.BodyFlagsPtr;            // includes the Static bit
        var vertexPool = (float3*)view.VertexPoolPtr;         // Polygon2D vertices, length == view.VertexCount
    }
}
```

Snapshot accessors throw `InvalidOperationException` when `IsQueryReady == false`.

> The snapshot and both query entry points return **raw pointers**, not `NativeArray`.
> A `NativeArray` built over foreign memory has a `default` safety handle
> (`ConvertExistingDataToNativeArray` never assigns `m_Safety`): as a job container field
> it is rejected by the schedule-time container validation, and indexing it on the main
> thread dereferences a null handle node. Raw pointers have neither problem, and match the
> shape the framework's chunk jobs already use. Element counts come from `view.BodyCount`,
> `view.VertexCount` and the query methods' `out count`. Consuming assemblies must enable
> `unsafe`.

### Memory and lifetime

- Collision scratch memory is owned by the `World`: **no `Dispose` needed**, it is released
  with `World.Dispose()`.
- Views and pointers are **valid for the current frame only** — any buffer growth relocates
  memory, so do not hold a reference across a structural change.
- `CollisionWorldView` additionally exposes capacity pre-allocation and diagnostic counters
  (`EnsureCapacity`, `OverflowCount`, and so on) for growing buffers up front, or for
  diagnosing "capacity too small, some collisions were dropped".
