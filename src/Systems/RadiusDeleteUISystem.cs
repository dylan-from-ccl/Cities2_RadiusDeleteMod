using Colossal.UI.Binding;
using Game.Tools;
using Game.UI;
using Game.UI.InGame;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

namespace RadiusDelete
{
    public partial class RadiusDeleteUISystem : UISystemBase
    {
        private const string ModId = "RadiusDelete";
        private ToolSystem m_ToolSystem;
        private RadiusDeleteTool m_RadiusDeleteTool;
        private DefaultToolSystem m_DefaultToolSystem;
        private BulldozeToolSystem m_BulldozeToolSystem;

        private ValueBinding<float> m_RadiusBinding;
        private ValueBinding<int> m_FiltersBinding;
        private ValueBinding<int> m_ActiveToolState; 
        private int m_LastToolState = -1;

        protected override void OnCreate()
        {
            base.OnCreate();
            
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_DefaultToolSystem = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            m_RadiusDeleteTool = World.GetOrCreateSystemManaged<RadiusDeleteTool>();
            m_BulldozeToolSystem = World.GetOrCreateSystemManaged<BulldozeToolSystem>();

            AddBinding(m_RadiusBinding = new ValueBinding<float>(ModId, "Radius", 30f));
            AddBinding(m_FiltersBinding = new ValueBinding<int>(ModId, "Filters", (int)(DeleteFilters.All ^ DeleteFilters.Surfaces)));
            AddBinding(m_ActiveToolState = new ValueBinding<int>(ModId, "ToolState", 0));

            AddBinding(new TriggerBinding(ModId, "ToggleTool", ToggleTool));
            AddBinding(new TriggerBinding<float>(ModId, "SetRadius", SetRadius));
            AddBinding(new TriggerBinding<int>(ModId, "SetFilter", SetFilter));

            m_ToolSystem.EventToolChanged += OnToolChanged;
        }

        protected override void OnUpdate()
        {
            base.OnUpdate();
            UpdateToolState(m_ToolSystem.activeTool);
        }

        private void ToggleTool()
        {
            if (m_ToolSystem.activeTool == m_RadiusDeleteTool)
            {
                m_ToolSystem.activeTool = m_BulldozeToolSystem;
            }
            else
            {
                m_ToolSystem.activeTool = m_RadiusDeleteTool;
            }
        }

        private void SetRadius(float radius)
        {
            m_RadiusDeleteTool.Radius = Mathf.Clamp(radius, 5f, 500f);
            m_RadiusBinding.Update(m_RadiusDeleteTool.Radius);
        }

        private void SetFilter(int filterFlag)
        {
            var filter = (DeleteFilters)filterFlag;
            if ((m_RadiusDeleteTool.ActiveFilters & filter) == filter)
                m_RadiusDeleteTool.ActiveFilters &= ~filter;
            else
                m_RadiusDeleteTool.ActiveFilters |= filter;

            m_FiltersBinding.Update((int)m_RadiusDeleteTool.ActiveFilters);
        }

        private void OnToolChanged(ToolBaseSystem tool)
        {
            int state = 0;
            if (tool != null)
            {
                if (tool == m_RadiusDeleteTool) 
                {
                    state = 2; 
                }
                else if (tool == m_BulldozeToolSystem || tool.toolID == "Bulldoze Tool")
                {
                    state = 1;
                }
            }
            PublishToolState(state);
        }


        private void UpdateToolState(ToolBaseSystem tool)
        {
            int state = 0;
            if (tool != null)
            {
                if (tool == m_RadiusDeleteTool)
                {
                    state = 2; // Our custom Radius Mode
                }
                else if (tool.toolID == "Bulldoze Tool")
                {
                    state = 1; // Vanilla or other Bulldoze mods
                }
            }
            PublishToolState(state);
        }

        private void PublishToolState(int state)
        {
            // UIUpdate runs continuously. Avoid sending an unchanged binding over the UI bridge
            // every frame; tool changes are rare compared with the update frequency.
            if (state == m_LastToolState) return;
            m_LastToolState = state;
            m_ActiveToolState.Update(state);
        }
        
        protected override void OnDestroy()
        {
            base.OnDestroy();
            m_ToolSystem.EventToolChanged -= OnToolChanged;
        }
    }
}
