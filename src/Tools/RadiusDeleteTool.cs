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
        private BufferLookup<Game.Net.ConnectedEdge> m_ConnectedEdgesLookup;
        private BufferLookup<Game.Areas.Node> m_AreaNodeLookup;

        // Tool settings: radius size and active filters (Surfaces are excluded by default)
        public float Radius = 30f;
        public DeleteFilters ActiveFilters = DeleteFilters.All ^ DeleteFilters.Surfaces;
        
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
            m_ConnectedEdgesLookup = SystemAPI.GetBufferLookup<Game.Net.ConnectedEdge>(true);
            m_AreaNodeLookup = SystemAPI.GetBufferLookup<Game.Areas.Node>(true);

            // Query for handling highlighted entities (cleanup)
            m_HighlightQuery = GetEntityQuery(ComponentType.ReadWrite<Game.Tools.Highlighted>());
        }

        protected override void OnStartRunning()
        {
            // Enable the "Apply" action (usually left mouse click) when tool activates
            if (applyAction != null) applyAction.shouldBeEnabled = true;
        }

        protected override void OnStopRunning()
        {
            // Disable input action and clear highlights when tool deactivates
            if (applyAction != null) applyAction.shouldBeEnabled = false;
            if (!m_HighlightQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.AddComponent<Game.Common.BatchesUpdated>(m_HighlightQuery);
                EntityManager.RemoveComponent<Game.Tools.Highlighted>(m_HighlightQuery);
            }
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
            // 1. STRUCTURAL CHANGES FIRST
            // Clear any lingering highlight components which moves entities in memory.
            if (!m_HighlightQuery.IsEmptyIgnoreFilter)
            {
                EntityManager.AddComponent<Game.Common.BatchesUpdated>(m_HighlightQuery);
                EntityManager.RemoveComponent<Game.Tools.Highlighted>(m_HighlightQuery);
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
            m_ConnectedEdgesLookup.Update(this);
            m_AreaNodeLookup.Update(this);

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
                        m_AreaSearchTree = m_AreaSearchSystem.GetSearchTree(true, out JobHandle areaDep),
                        m_Transform = m_Transform
                    };

                    JobHandle searchHandle = searchJob.Schedule(JobHandle.CombineDependencies(objDep, netDep, JobHandle.CombineDependencies(areaDep, inputDeps)));
                    searchHandle.Complete();

                    // Perform highlighting for valid targets within the radius when not actively deleting
                    if (applyAction != null && !applyAction.IsPressed())
                    {
                        EntityCommandBuffer highlightBuffer = m_ToolOutputBarrier.CreateCommandBuffer();

                        for (int i = 0; i < targets.Length; i++)
                        {
                            Entity entity = targets[i];
                            if (IsTypeValid(entity, ActiveFilters, groundPos.y))
                            {
                                highlightBuffer.AddComponent<Game.Tools.Highlighted>(entity);
                                highlightBuffer.AddComponent<Game.Common.BatchesUpdated>(entity);

                                // If the targeted entity is a node, highlight connected edges as they are included in deletion logic
                                if (EntityManager.HasComponent<Game.Net.Node>(entity))
                                {
                                    if (m_ConnectedEdgesLookup.TryGetBuffer(entity, out var connections))
                                    {
                                        for (int j = 0; j < connections.Length; j++)
                                        {
                                            Entity edgeEntity = connections[j].m_Edge;
                                            if (EntityManager.Exists(edgeEntity))
                                            {
                                                highlightBuffer.AddComponent<Game.Tools.Highlighted>(edgeEntity);
                                                highlightBuffer.AddComponent<Game.Common.BatchesUpdated>(edgeEntity);
                                            }
                                        }
                                    }
                                }
                            }
                        }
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
                        inputDeps.Complete();
                        DeleteInRadius(groundPos, Radius, ActiveFilters);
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
                

        private void DeleteInRadius(float3 center, float radius, DeleteFilters filters)
        {
            // Retrieve spatial search trees for objects, networks, and areas
            var objTree = m_ObjectSearchSystem.GetStaticSearchTree(true, out JobHandle objDep);
            var netTree = m_NetSearchSystem.GetNetSearchTree(true, out JobHandle netDep);
            var areaTree = m_AreaSearchSystem.GetSearchTree(true, out JobHandle areaDep);
            objDep.Complete();
            netDep.Complete();
            areaDep.Complete();

            NativeList<Entity> rawResults = new NativeList<Entity>(Allocator.TempJob); 
            
            try 
            {
                // Run the search job synchronously to find all potential entities in range
                RadiusDeleteSearchJob searchJob = new RadiusDeleteSearchJob
                {
                    m_Results = rawResults,
                    m_Center = center,
                    m_RadiusSq = radius * radius,
                    m_SearchBounds = new Bounds2(center.xz - radius, center.xz + radius),
                    m_ObjectSearchTree = objTree,
                    m_NetSearchTree = netTree,
                    m_AreaSearchTree = areaTree,
                    m_Transform = m_Transform
                };
                searchJob.Run();

                NativeParallelHashSet<Entity> finalDeleteSet = new NativeParallelHashSet<Entity>(500, Allocator.Temp);

                try
                {
                    // Iterate through raw results to validate and filter them
                    for (int i = 0; i < rawResults.Length; i++)
                    {
                        Entity entity = rawResults[i];
                        if (!EntityManager.Exists(entity)) continue;

                        // Check if entity matches active filters and depth rules
                        if (IsTypeValid(entity, filters, center.y))
                        {
                            finalDeleteSet.Add(entity);

                            // If deleting a Network Node, also find and delete attached Edges
                            if (EntityManager.HasComponent<Game.Net.Node>(entity))
                            {
                                if (m_ConnectedEdgesLookup.TryGetBuffer(entity, out var connections))
                                {
                                    for (int j = 0; j < connections.Length; j++)
                                    {
                                        if (EntityManager.Exists(connections[j].m_Edge))
                                            finalDeleteSet.Add(connections[j].m_Edge);
                                    }
                                }
                            }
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
            finally
            {
                if (rawResults.IsCreated) rawResults.Dispose();
            }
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

            Entity definition = buffer.CreateEntity();
            CreationDefinition creation = new CreationDefinition
            {
                m_Original = original,
                m_Flags = CreationFlags.Delete
            };

            if (m_EdgeLookup.TryGetComponent(original, out var edge) &&
                m_CurveLookup.TryGetComponent(original, out var curve))
            {
                NetCourse course = default;
                course.m_Curve = curve.m_Bezier;
                course.m_Length = MathUtils.Length(course.m_Curve);
                course.m_FixedIndex = -1;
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
            else if (m_NodeLookup.TryGetComponent(original, out var node))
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
            else if (m_Transform.TryGetComponent(original, out var transform))
            {
                // ObjectDefinition is required for buildings, vegetation, and props. Supplying the
                // original world transform matches vanilla deletion definitions without attempting
                // to delete owned children independently.
                ObjectDefinition objectDefinition = new ObjectDefinition
                {
                    m_Position = transform.m_Position,
                    m_Rotation = transform.m_Rotation,
                    m_ParentMesh = -1,
                    m_Probability = 100,
                    m_PrefabSubIndex = -1
                };
                buffer.AddComponent(definition, objectDefinition);
            }
            else if (m_AreaNodeLookup.TryGetBuffer(original, out var areaNodes))
            {
                // Area deletion needs its polygon snapshot; copying it into the definition keeps
                // surface processing inside the supported area modification pipeline.
                buffer.AddBuffer<Game.Areas.Node>(definition).CopyFrom(areaNodes.AsNativeArray());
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
        [ReadOnly] public ComponentLookup<Game.Objects.Transform> m_Transform;

        public void Execute()
        {
            // Object & Network iterators
            RadiusIterator iterator = new RadiusIterator { m_Center = m_Center, m_RadiusSq = m_RadiusSq, m_SearchBounds = m_SearchBounds, m_Results = m_Results, m_Transform = m_Transform };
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
        [ReadOnly] public ComponentLookup<Game.Objects.Transform> m_Transform;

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
