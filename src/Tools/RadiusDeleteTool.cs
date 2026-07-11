using Colossal.Collections;
using Colossal.Logging;
using Colossal.Mathematics;
using Game.Areas;
using Game.Common;
using Game.Input;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace RadiusDelete
{
    public struct RadiusDeleteHighlight : IComponentData { }

    [System.Flags]
    public enum DeleteFilters
    {
        None = 0, Networks = 1, Buildings = 2, Trees = 4, Plants = 8, Props = 16, Surfaces = 32, All = 63
    }

    
    public partial class RadiusDeleteTool : BulldozeToolSystem
    {
        // Systems required for rendering overlays and searching spatial structures
        private OverlayRenderSystem m_OverlayRenderSystem;
        private Game.Objects.SearchSystem m_ObjectSearchSystem;
        private Game.Net.SearchSystem m_NetSearchSystem;
        private Game.Areas.SearchSystem m_AreaSearchSystem;
        private EntityQuery m_HighlightQuery;
        private EntityQuery m_HighlightNeedsBatchQuery;

        // Use a barrier for safe deletion command buffering (prevents race conditions)
        private ToolOutputBarrier m_ToolOutputBarrier;

        // ComponentLookups allow efficient access to entity component data during jobs
        private ComponentLookup<PrefabRef> m_PrefabRef;
        private ComponentLookup<BuildingData> m_BuildingData;
        private ComponentLookup<TreeData> m_TreeData;
        private ComponentLookup<ObjectData> m_ObjectData;
        private ComponentLookup<PlantData> m_PlantData;
        private ComponentLookup<Game.Objects.Transform> m_Transform;
        private ComponentLookup<Game.Net.Edge> m_EdgeLookup;
        private ComponentLookup<Game.Net.Node> m_NodeLookup;
        private ComponentLookup<Game.Net.Curve> m_CurveLookup;
        private ComponentLookup<Game.Net.Fixed> m_FixedLookup;
        private ComponentLookup<Game.Objects.Elevation> m_ObjectElevationLookup;
        private ComponentLookup<Game.Tools.LocalTransformCache> m_LocalTransformCacheLookup;
        private BufferLookup<Game.Areas.Node> m_AreaNodeLookup;
        private BufferLookup<Game.Tools.LocalNodeCache> m_LocalNodeCacheLookup;

        // A held input action remains pressed for many simulation frames. Remember the last
        // processed point so a stationary click cannot enqueue identical deletion definitions.
        private bool m_HasLastDeletePosition;
        private float3 m_LastDeletePosition;

        // Tool settings: radius size and active filters (Surfaces are excluded by default)
        public float Radius { get; private set; } = 30f;
        public DeleteFilters ActiveFilters { get; private set; } = DeleteFilters.All ^ DeleteFilters.Surfaces;

        public void SetRadius(float radius)
        {
            // UI values cross a serialization boundary. Reject non-finite values before they can
            // poison bounds calculations or native spatial-tree iteration.
            if (!float.IsNaN(radius) && !float.IsInfinity(radius))
                Radius = math.clamp(radius, 5f, 500f);
        }

        public void ToggleFilter(int filterFlag)
        {
            // Accept exactly one known flag. This prevents arbitrary integers from enabling
            // undefined destructive behavior if a stale or third-party UI invokes the binding.
            int knownMask = (int)DeleteFilters.All;
            if (filterFlag <= 0 || (filterFlag & ~knownMask) != 0 || (filterFlag & (filterFlag - 1)) != 0) return;
            DeleteFilters filter = (DeleteFilters)filterFlag;
            ActiveFilters ^= filter;
        }
        
        public override string toolID => "Bulldoze Tool";

        protected override void OnCreate()
        {
            base.OnCreate();
            // Retrieve necessary game systems
            m_OverlayRenderSystem = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            m_ObjectSearchSystem = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>();
            m_NetSearchSystem = World.GetOrCreateSystemManaged<Game.Net.SearchSystem>();
            m_AreaSearchSystem = World.GetOrCreateSystemManaged<Game.Areas.SearchSystem>();
            m_ToolOutputBarrier = World.GetOrCreateSystemManaged<ToolOutputBarrier>();

            // Initialize component lookups
            m_PrefabRef = SystemAPI.GetComponentLookup<PrefabRef>(true);
            m_BuildingData = SystemAPI.GetComponentLookup<BuildingData>(true);
            m_TreeData = SystemAPI.GetComponentLookup<TreeData>(true);
            m_ObjectData = SystemAPI.GetComponentLookup<ObjectData>(true);
            m_PlantData = SystemAPI.GetComponentLookup<PlantData>(true);
            m_Transform = SystemAPI.GetComponentLookup<Game.Objects.Transform>(true);
            m_EdgeLookup = SystemAPI.GetComponentLookup<Game.Net.Edge>(true);
            m_NodeLookup = SystemAPI.GetComponentLookup<Game.Net.Node>(true);
            m_CurveLookup = SystemAPI.GetComponentLookup<Game.Net.Curve>(true);
            m_FixedLookup = SystemAPI.GetComponentLookup<Game.Net.Fixed>(true);
            m_ObjectElevationLookup = SystemAPI.GetComponentLookup<Game.Objects.Elevation>(true);
            m_LocalTransformCacheLookup = SystemAPI.GetComponentLookup<Game.Tools.LocalTransformCache>(true);
            m_AreaNodeLookup = SystemAPI.GetBufferLookup<Game.Areas.Node>(true);
            m_LocalNodeCacheLookup = SystemAPI.GetBufferLookup<Game.Tools.LocalNodeCache>(true);

            // Query for handling highlighted entities (cleanup)
            m_HighlightQuery = GetEntityQuery(ComponentType.ReadOnly<RadiusDeleteHighlight>());
            m_HighlightNeedsBatchQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Tools.Highlighted>(), ComponentType.ReadOnly<RadiusDeleteHighlight>() },
                None = new[] { ComponentType.ReadOnly<Game.Common.BatchesUpdated>() }
            });
        }

        protected override void OnStartRunning()
        {
            // Enable the "Apply" action (usually left mouse click) when tool activates
            if (applyAction != null) applyAction.shouldBeEnabled = true;
            m_HasLastDeletePosition = false;
        }

        protected override void OnStopRunning()
        {
            // Disable input action and clear highlights when tool deactivates
            if (applyAction != null) applyAction.shouldBeEnabled = false;
            applyMode = ApplyMode.None;
            if (!m_HighlightQuery.IsEmptyIgnoreFilter)
            {
                if (!m_HighlightNeedsBatchQuery.IsEmptyIgnoreFilter)
                    EntityManager.AddComponent<Game.Common.BatchesUpdated>(m_HighlightNeedsBatchQuery);
                EntityManager.RemoveComponent<Game.Tools.Highlighted>(m_HighlightQuery);
                EntityManager.RemoveComponent<RadiusDeleteHighlight>(m_HighlightQuery);
            }
            m_HasLastDeletePosition = false;
        }

        public override void InitializeRaycast()
        {
            base.InitializeRaycast();
            // Configure the raycast to only hit Terrain. 
            // This ensures the tool cursor stays on the ground and ignores buildings/objects blocking the view.
            m_ToolRaycastSystem.typeMask = TypeMask.Terrain;
            m_ToolRaycastSystem.collisionMask = CollisionMask.OnGround | CollisionMask.Overground;
        }

        public override PrefabBase GetPrefab() => null;
        public override bool TrySetPrefab(PrefabBase prefab) => false;

        
        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            // Tool definition consumers only commit definitions while the active tool reports
            // ApplyMode.Apply. Reset the one-frame signal before processing the current input;
            // the pressed branch below raises it only when it queues a deletion batch.
            applyMode = ApplyMode.None;

            // 1. STRUCTURAL CHANGES FIRST
            // Clear any lingering highlight components which moves entities in memory.
            if (!m_HighlightQuery.IsEmptyIgnoreFilter)
            {
                if (!m_HighlightNeedsBatchQuery.IsEmptyIgnoreFilter)
                    EntityManager.AddComponent<Game.Common.BatchesUpdated>(m_HighlightNeedsBatchQuery);
                EntityManager.RemoveComponent<Game.Tools.Highlighted>(m_HighlightQuery);
                EntityManager.RemoveComponent<RadiusDeleteHighlight>(m_HighlightQuery);
            }

            // 2. REFRESH LOOKUPS AFTER STRUCTURAL CHANGES
            m_PrefabRef.Update(this);
            m_BuildingData.Update(this);
            m_TreeData.Update(this);
            m_ObjectData.Update(this);
            m_PlantData.Update(this);
            m_Transform.Update(this);
            m_EdgeLookup.Update(this);
            m_NodeLookup.Update(this);
            m_CurveLookup.Update(this);
            m_FixedLookup.Update(this);
            m_ObjectElevationLookup.Update(this);
            m_LocalTransformCacheLookup.Update(this);
            m_AreaNodeLookup.Update(this);
            m_LocalNodeCacheLookup.Update(this);

            try
            {
                // Perform raycast to find the cursor position on the terrain
                if (!GetRaycastResult(out Entity e, out RaycastHit hit) || hit.m_HitPosition.Equals(float3.zero))
                {
                    return inputDeps;
                }

                float3 groundPos = hit.m_HitPosition;

                NativeList<Entity> targets = new NativeList<Entity>(Allocator.TempJob);
                try
                {
                    // Run a search query around the cursor position. 
                    RadiusDeleteSearchJob searchJob = new RadiusDeleteSearchJob
                    {
                        m_Results = targets,
                        m_Center = groundPos,
                        m_RadiusSq = Radius * Radius,
                        m_SearchBounds = new Bounds2(groundPos.xz - Radius, groundPos.xz + Radius),
                        m_ObjectSearchTree = m_ObjectSearchSystem.GetStaticSearchTree(true, out JobHandle objDep),
                        m_NetSearchTree = m_NetSearchSystem.GetNetSearchTree(true, out JobHandle netDep),
                        m_AreaSearchTree = m_AreaSearchSystem.GetSearchTree(true, out JobHandle areaDep)
                    };

                    JobHandle searchHandle = searchJob.Schedule(JobHandle.CombineDependencies(objDep, netDep, JobHandle.CombineDependencies(areaDep, inputDeps)));
                    searchHandle.Complete();

                    // Perform highlighting for valid targets within the radius when not actively deleting
                    if (applyAction != null && !applyAction.IsPressed())
                    {
                        EntityCommandBuffer highlightBuffer = m_ToolOutputBarrier.CreateCommandBuffer();
                        NativeParallelHashSet<Entity> highlightSet = new NativeParallelHashSet<Entity>(math.max(16, targets.Length), Allocator.Temp);

                        for (int i = 0; i < targets.Length; i++)
                        {
                            Entity entity = targets[i];
                            if (IsTypeValid(entity, ActiveFilters, groundPos.y))
                                AddWithGrowth(ref highlightSet, entity);
                        }

                        // Object and network search trees may return the same entity, and several
                        // selected nodes may share an edge. Emitting each structural command once
                        // prevents deferred command-buffer playback failures.
                        NativeArray<Entity> highlights = highlightSet.ToNativeArray(Allocator.Temp);
                        for (int i = 0; i < highlights.Length; i++)
                        {
                            Entity entity = highlights[i];
                            // Claim ownership only when this tool also creates the highlight. An
                            // existing highlight belongs to another game system and must survive
                            // our next-frame cleanup unchanged.
                            if (!EntityManager.HasComponent<Game.Tools.Highlighted>(entity))
                            {
                                highlightBuffer.AddComponent<Game.Tools.Highlighted>(entity);
                                highlightBuffer.AddComponent<RadiusDeleteHighlight>(entity);
                                if (!EntityManager.HasComponent<Game.Common.BatchesUpdated>(entity))
                                    highlightBuffer.AddComponent<Game.Common.BatchesUpdated>(entity);
                            }
                        }
                        highlights.Dispose();
                        highlightSet.Dispose();
                    }

                    // Queue a job to draw the tool's visual radius circle on the overlay
                    RadiusDeleteVisualizationJob vizJob = new RadiusDeleteVisualizationJob()
                    {
                        m_OverlayBuffer = m_OverlayRenderSystem.GetBuffer(out JobHandle outJobHandle),
                        m_Position = groundPos,
                        m_Radius = Radius,
                        m_Color = new UnityEngine.Color(1f, 0f, 0f, 0.4f)
                    };
                    inputDeps = vizJob.Schedule(JobHandle.CombineDependencies(searchHandle, outJobHandle));
                    m_OverlayRenderSystem.AddBufferWriter(inputDeps);

                    // Check if the user is clicking or dragging (Apply Action)
                    if (applyAction != null && applyAction.IsPressed())
                    {
                        float minimumTravel = math.max(1f, Radius * 0.25f);
                        if (!m_HasLastDeletePosition || math.distancesq(groundPos, m_LastDeletePosition) >= minimumTravel * minimumTravel)
                        {
                            inputDeps.Complete();
                            applyMode = ApplyMode.Apply;
                            DeleteTargets(targets, groundPos, ActiveFilters);
                            m_LastDeletePosition = groundPos;
                            m_HasLastDeletePosition = true;
                        }
                    }
                    else
                    {
                        m_HasLastDeletePosition = false;
                    }
                }
                finally
                {
                    // Ensure the temporary target list is disposed to prevent memory leaks
                    if (targets.IsCreated) targets.Dispose();
                }
            }
            catch (System.Exception ex)
            {
                RadiusDeleteMod.Log.Warn($"RadiusTool Update Error: {ex.ToString()}");
            }

            return inputDeps;
        }
                

        private void DeleteTargets(NativeList<Entity> rawResults, float3 center, DeleteFilters filters)
        {
            NativeParallelHashSet<Entity> finalDeleteSet = new NativeParallelHashSet<Entity>(math.max(16, rawResults.Length), Allocator.Temp);

            try
            {
                // Iterate through the already-completed preview results. Reusing this collection
                // avoids querying and synchronizing all three spatial trees a second time.
                for (int i = 0; i < rawResults.Length; i++)
                {
                    Entity entity = rawResults[i];
                    if (!EntityManager.Exists(entity)) continue;

                    if (IsTypeValid(entity, filters, center.y))
                    {
                        // The net search already returns intersecting edges. Expanding every node
                        // to all connected edges could delete underground or out-of-radius roads.
                        AddWithGrowth(ref finalDeleteSet, entity);
                    }
                }

                // Create normal tool definitions instead of mutating live simulation entities.
                // Current game systems consume these definitions and perform the complicated
                // ownership, network, upgrade, and sub-object cleanup in the correct order.
                if (finalDeleteSet.Count() > 0)
                {
                    EntityCommandBuffer buffer = m_ToolOutputBarrier.CreateCommandBuffer();
                    var deleteArray = finalDeleteSet.ToNativeArray(Allocator.Temp);

                    for (int i = 0; i < deleteArray.Length; i++)
                    {
                        Entity currentEntity = deleteArray[i];
                        CreateDeleteDefinition(currentEntity, ref buffer);
                    }

                    deleteArray.Dispose();
                }
            }
            finally
            {
                if (finalDeleteSet.IsCreated) finalDeleteSet.Dispose();
            }
        }

        private static void AddWithGrowth(ref NativeParallelHashSet<Entity> set, Entity entity)
        {
            if (set.Add(entity) || set.Contains(entity)) return;

            // Capacity is a correctness boundary for native hash sets, so grow and retry instead
            // of silently dropping dense-map targets when the initial estimate is exhausted.
            int current = math.max(1, set.Capacity);
            int next = current <= int.MaxValue / 2 ? current * 2 : int.MaxValue;
            if (next == current) return;
            set.Capacity = next;
            set.Add(entity);
        }

        
        /// <summary>
        /// Creates the same definition shape used by the 1.6 bulldoze tool. The definition is a
        /// short-lived request; it deliberately contains a snapshot of the original geometry so
        /// the game's modification systems can update topology even after the source is removed.
        /// </summary>
        private void CreateDeleteDefinition(Entity original, ref EntityCommandBuffer buffer)
        {
            // Selection and playback occur at different points in the frame. Never create a
            // destructive request for an entity that has already left the simulation lifecycle.
            if (!EntityManager.Exists(original) || EntityManager.HasComponent<Game.Common.Deleted>(original) ||
                EntityManager.HasComponent<Game.Tools.Temp>(original))
            {
                return;
            }

            bool isEdge = m_EdgeLookup.HasComponent(original) && m_CurveLookup.HasComponent(original);
            bool isNode = m_NodeLookup.HasComponent(original);
            bool isObject = m_Transform.HasComponent(original);
            bool isArea = m_AreaNodeLookup.HasBuffer(original);
            if (!isEdge && !isNode && !isObject && !isArea)
            {
                RadiusDeleteMod.Log.Warn($"Skipped unsupported delete target {original} without a valid definition payload.");
                return;
            }

            Entity definition = buffer.CreateEntity();
            CreationDefinition creation = new CreationDefinition
            {
                m_Original = original,
                m_Flags = CreationFlags.Delete
            };

            if (isEdge && m_EdgeLookup.TryGetComponent(original, out var edge) &&
                m_CurveLookup.TryGetComponent(original, out var curve))
            {
                NetCourse course = default;
                course.m_Curve = curve.m_Bezier;
                course.m_Length = MathUtils.Length(course.m_Curve);
                course.m_FixedIndex = m_FixedLookup.TryGetComponent(original, out var fixedData) ? fixedData.m_Index : -1;
                course.m_StartPosition.m_Entity = edge.m_Start;
                course.m_StartPosition.m_Position = course.m_Curve.a;
                course.m_StartPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.StartTangent(course.m_Curve));
                course.m_StartPosition.m_CourseDelta = 0f;
                course.m_EndPosition.m_Entity = edge.m_End;
                course.m_EndPosition.m_Position = course.m_Curve.d;
                course.m_EndPosition.m_Rotation = NetUtils.GetNodeRotation(MathUtils.EndTangent(course.m_Curve));
                course.m_EndPosition.m_CourseDelta = 1f;
                buffer.AddComponent(definition, course);
            }
            else if (isNode && m_NodeLookup.TryGetComponent(original, out var node))
            {
                NetCourse course = default;
                course.m_Curve = new Bezier4x3(node.m_Position, node.m_Position, node.m_Position, node.m_Position);
                course.m_Length = 0f;
                course.m_FixedIndex = -1;
                course.m_StartPosition.m_Entity = original;
                course.m_StartPosition.m_Position = node.m_Position;
                course.m_StartPosition.m_Rotation = node.m_Rotation;
                course.m_EndPosition = course.m_StartPosition;
                course.m_EndPosition.m_CourseDelta = 1f;
                buffer.AddComponent(definition, course);
            }
            else if (isObject && m_Transform.TryGetComponent(original, out var transform))
            {
                // ObjectDefinition is required for buildings, vegetation, and props. Supplying the
                // original world transform matches vanilla deletion definitions without attempting
                // to delete owned children independently.
                ObjectDefinition objectDefinition = new ObjectDefinition
                {
                    m_Position = transform.m_Position,
                    m_Rotation = transform.m_Rotation,
                    m_LocalPosition = transform.m_Position,
                    m_LocalRotation = transform.m_Rotation,
                    m_ParentMesh = -1,
                    m_Probability = 100,
                    m_PrefabSubIndex = -1
                };
                if (m_ObjectElevationLookup.TryGetComponent(original, out var elevation))
                {
                    objectDefinition.m_Elevation = elevation.m_Elevation;
                    objectDefinition.m_ParentMesh = ObjectUtils.GetSubParentMesh(elevation.m_Flags);
                }
                if (m_LocalTransformCacheLookup.TryGetComponent(original, out var localTransform))
                {
                    objectDefinition.m_LocalPosition = localTransform.m_Position;
                    objectDefinition.m_LocalRotation = localTransform.m_Rotation;
                    objectDefinition.m_ParentMesh = localTransform.m_ParentMesh;
                    objectDefinition.m_GroupIndex = localTransform.m_GroupIndex;
                    objectDefinition.m_Probability = localTransform.m_Probability;
                    objectDefinition.m_PrefabSubIndex = localTransform.m_PrefabSubIndex;
                }
                buffer.AddComponent(definition, objectDefinition);
            }
            else if (isArea && m_AreaNodeLookup.TryGetBuffer(original, out var areaNodes))
            {
                // Area deletion needs its polygon snapshot; copying it into the definition keeps
                // surface processing inside the supported area modification pipeline.
                buffer.AddBuffer<Game.Areas.Node>(definition).CopyFrom(areaNodes.AsNativeArray());
                if (m_LocalNodeCacheLookup.TryGetBuffer(original, out var cachedNodes))
                    buffer.AddBuffer<Game.Tools.LocalNodeCache>(definition).CopyFrom(cachedNodes.AsNativeArray());
            }

            buffer.AddComponent(definition, creation);
            buffer.AddComponent<Game.Common.Updated>(definition);
        }

        private bool IsTypeValid(Entity entity, DeleteFilters active, float surfaceHeight)
        {
            if (EntityManager.HasComponent<Game.Common.Deleted>(entity)) return false;

            // Filter out entities based on elevation (to skip underground objects)
            if (EntityManager.HasComponent<Game.Net.Elevation>(entity))
            {
                var elevation = EntityManager.GetComponentData<Game.Net.Elevation>(entity);
                if (elevation.m_Elevation.x < 0) return false;
            }

            // Depth check: prevent deleting objects deep underground (like subway tunnels)
            if (EntityManager.HasComponent<Game.Objects.Transform>(entity))
            {
                var transform = EntityManager.GetComponentData<Game.Objects.Transform>(entity);
                if (transform.m_Position.y < surfaceHeight - 18.0f) return false;
            }

            if (EntityManager.HasComponent<Game.Objects.Marker>(entity)) return false;

            // Fixed network chains and compound ownership graphs require vanilla's recursive
            // multi-definition expansion. A partial root request can leave live references to a
            // removed entity, so this compatibility release deliberately leaves them untouched.
            if (EntityManager.HasComponent<Game.Net.Node>(entity) ||
                EntityManager.HasComponent<Game.Net.Fixed>(entity) ||
                EntityManager.HasComponent<Game.Objects.Attached>(entity) ||
                EntityManager.HasComponent<Game.Objects.Attachment>(entity))
                return false;
            if (EntityManager.HasBuffer<Game.Buildings.InstalledUpgrade>(entity) && EntityManager.GetBuffer<Game.Buildings.InstalledUpgrade>(entity, true).Length > 0)
                return false;
            if (EntityManager.HasBuffer<Game.Net.SubNet>(entity) && EntityManager.GetBuffer<Game.Net.SubNet>(entity, true).Length > 0)
                return false;
            if (EntityManager.HasBuffer<Game.Areas.SubArea>(entity) && EntityManager.GetBuffer<Game.Areas.SubArea>(entity, true).Length > 0)
                return false;
            // A normal building's decorative and functional children are commonly represented by
            // SubObject buffers. The supported building deletion pipeline owns their cleanup, so
            // the parent must remain selectable; independently owned hits are still rejected below.
            if (EntityManager.HasBuffer<Game.Objects.SubObject>(entity) &&
                EntityManager.GetBuffer<Game.Objects.SubObject>(entity, true).Length > 0 &&
                !EntityManager.HasComponent<Game.Buildings.Building>(entity))
                return false;

            // Special handling for Surfaces (Areas)
            // Only delete if manually placed (no owner) or modified by user (overridden)
            if (EntityManager.HasComponent<Game.Areas.Surface>(entity))
            {
                if ((active & DeleteFilters.Surfaces) == 0) return false;
                bool hasOwner = EntityManager.HasComponent<Game.Common.Owner>(entity) && EntityManager.GetComponentData<Game.Common.Owner>(entity).m_Owner != Entity.Null;
                bool isOverridden = EntityManager.HasComponent<Game.Common.Overridden>(entity);
                if (!hasOwner || isOverridden) return true;
                return false;
            }

            // Handle objects with an Owner (e.g., props or extensions attached to a building)
            if (EntityManager.HasComponent<Game.Common.Owner>(entity) && EntityManager.GetComponentData<Game.Common.Owner>(entity).m_Owner != Entity.Null)
            {
                // Owned extensions, upgrades, props, and sub-buildings must be removed through
                // their parent's bulldoze definition. Creating an independent definition without
                // the complete OwnerDefinition graph can leave the parent pointing at dead data.
                return false;
            }

            if (!EntityManager.HasComponent<PrefabRef>(entity)) return false;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            if (prefab == Entity.Null || !EntityManager.Exists(prefab)) return false;

            // Check against the ActiveFilters bitmask
            if (EntityManager.HasComponent<BuildingData>(prefab)) 
                return (active & DeleteFilters.Buildings) != 0;
            if (EntityManager.HasComponent<TreeData>(prefab)) 
                return (active & DeleteFilters.Trees) != 0;
            if (EntityManager.HasComponent<PlantData>(prefab)) 
                return (active & DeleteFilters.Plants) != 0;
            if (EntityManager.HasComponent<ObjectData>(prefab)) 
                return (active & DeleteFilters.Props) != 0;

            if (EntityManager.HasComponent<Game.Net.Edge>(entity) || EntityManager.HasComponent<Game.Net.Node>(entity))
                return (active & DeleteFilters.Networks) != 0;

            return false;
        }

        [BurstCompile]
        private struct RadiusDeleteVisualizationJob : IJob
        {
            public OverlayRenderSystem.Buffer m_OverlayBuffer;
            public float3 m_Position;
            public float m_Radius;
            public UnityEngine.Color m_Color;
            public void Execute() 
            { 
                // Draw a circle on the overlay system
                m_OverlayBuffer.DrawCircle(m_Color, default, m_Radius / 20f, 0, new float2(0, 1), m_Position, m_Radius * 2f);
            }
        }
    }

    // Job to query the spatial quadtrees for entities within the radius
    [BurstCompile]
    public struct RadiusDeleteSearchJob : IJob
    {
        public NativeList<Entity> m_Results;
        public float3 m_Center;
        public float m_RadiusSq;
        public Bounds2 m_SearchBounds;
        [ReadOnly] public NativeQuadTree<Entity, QuadTreeBoundsXZ> m_ObjectSearchTree;
        [ReadOnly] public NativeQuadTree<Entity, QuadTreeBoundsXZ> m_NetSearchTree;
        [ReadOnly] public NativeQuadTree<AreaSearchItem, QuadTreeBoundsXZ> m_AreaSearchTree; // Corrected: Uses AreaSearchItem type
        public void Execute()
        {
            // Object & Network iterators
            RadiusIterator iterator = new RadiusIterator { m_Center = m_Center, m_RadiusSq = m_RadiusSq, m_SearchBounds = m_SearchBounds, m_Results = m_Results };
            m_ObjectSearchTree.Iterate(ref iterator);
            m_NetSearchTree.Iterate(ref iterator);
            // Specialized iterator for AreaSearchItem
            AreaRadiusIterator areaIterator = new AreaRadiusIterator { m_Center = m_Center, m_RadiusSq = m_RadiusSq, m_SearchBounds = m_SearchBounds, m_Results = m_Results };
            m_AreaSearchTree.Iterate(ref areaIterator);
        }
    }

    // Iterator struct for standard Entity-based QuadTrees
    public struct RadiusIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
    {
        public float3 m_Center;
        public float m_RadiusSq;
        public Bounds2 m_SearchBounds;
        public NativeList<Entity> m_Results;
        // Check if a quadtree node overlaps the search area
        public bool Intersect(QuadTreeBoundsXZ bounds)
        {
            float3 min = bounds.m_Bounds.min; float3 max = bounds.m_Bounds.max;
            bool overlapX = (max.x >= m_SearchBounds.min.x) && (min.x <= m_SearchBounds.max.x);
            bool overlapZ = (max.z >= m_SearchBounds.min.y) && (min.z <= m_SearchBounds.max.y);
            return overlapX && overlapZ;
        }

        // Check if specific entity bounds are within the radius
        public void Iterate(QuadTreeBoundsXZ bounds, Entity entity)
        {
            if (Intersect(bounds))
            {
                // Calculate the closest point on the entity's bounding box to the center.
                // This ensures large objects are detected even if their center point is outside the radius.
                float3 closestPoint = math.clamp(m_Center, bounds.m_Bounds.min, bounds.m_Bounds.max);
                if (math.distancesq(closestPoint, m_Center) <= m_RadiusSq)
                {
                    m_Results.Add(entity);
                }
            }
        }
    }

    public struct AreaRadiusIterator : INativeQuadTreeIterator<AreaSearchItem, QuadTreeBoundsXZ>
    {
        public float3 m_Center;
        public float m_RadiusSq;
        public Bounds2 m_SearchBounds;
        public NativeList<Entity> m_Results;

        public bool Intersect(QuadTreeBoundsXZ bounds)
        {
            float3 min = bounds.m_Bounds.min; float3 max = bounds.m_Bounds.max;
            bool overlapX = (max.x >= m_SearchBounds.min.x) && (min.x <= m_SearchBounds.max.x);
            bool overlapZ = (max.z >= m_SearchBounds.min.y) && (min.z <= m_SearchBounds.max.y);
            return overlapX && overlapZ;
        }

        public void Iterate(QuadTreeBoundsXZ bounds, AreaSearchItem item)
        {
            if (Intersect(bounds))
            {
                float3 closestPoint = math.clamp(m_Center, bounds.m_Bounds.min, bounds.m_Bounds.max);
                if (math.distancesq(closestPoint, m_Center) <= m_RadiusSq)
                {
                    m_Results.Add(item.m_Area); // Extract the Area entity from the search item
                }
            }
        }
    }
}
