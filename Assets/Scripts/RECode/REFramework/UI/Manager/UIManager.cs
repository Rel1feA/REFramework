using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;

namespace RECode.REFramework
{
    public enum E_UI_Layer
    {
        Bot,
        Top,
        Mid,
        System
    }

    public enum E_UI_Canvas
    {
        Static,
        Dynamic
    }

    public class UIManager : MonoSingleton<UIManager>
    {
        // 同一预制体可以被不同的调用方打开，每次请求都有自己的目标层级和回调。
        private sealed class OpenRequest
        {
            public Type panelType;
            public Transform parent;
            public UnityAction<BasePanel> onShownCallback;
        }

        // 同名面板共用一个队列，队列中的请求按调用顺序处理。
        private readonly Dictionary<string, Queue<OpenRequest>> pendingRequestsDic = new();

        // 按实例记录，最后一个元素是最近显示的面板。
        private readonly List<BasePanel> visiblePanelsList = new();
        private readonly List<BasePanel> cachedPanelsList = new();

        private readonly Dictionary<string, Transform> layerParentsDic = new();
        private GameObject staticCanvas;
        private GameObject dynamicCanvas;
        private GameObject eventSystem;
        private Transform poolRoot;

        #region 初始化与层级

        protected override void Awake()
        {
            base.Awake();
            if (Instance != this) return;

            staticCanvas = LoadCanvas(E_UI_Canvas.Static, "UI/StaticCanvas");
            dynamicCanvas = LoadCanvas(E_UI_Canvas.Dynamic, "UI/DynamicCanvas");
            eventSystem = ResourcesManager.Instance.Load<GameObject>("UI/EventSystem");
            if (eventSystem != null)
                DontDestroyOnLoad(eventSystem);
            else
                Debug.LogError("[UI] 找不到 UI/EventSystem 预制体");
        }

        private GameObject LoadCanvas(E_UI_Canvas canvas, string path)
        {
            GameObject root = ResourcesManager.Instance.Load<GameObject>(path);
            if (root == null)
            {
                Debug.LogError($"[UI] 找不到 Canvas 预制体 {path}");
                return null;
            }

            DontDestroyOnLoad(root);
            foreach (E_UI_Layer layer in Enum.GetValues(typeof(E_UI_Layer)))
            {
                Transform parent = root.transform.Find(layer.ToString());
                if (parent == null)
                {
                    Debug.LogError($"[UI] {path} 缺少层级 {layer}");
                    continue;
                }

                layerParentsDic[GetLayerKey(canvas, layer)] = parent;
            }
            return root;
        }

        private static string GetLayerKey(E_UI_Canvas canvas, E_UI_Layer layer)
        {
            return $"{canvas}/{layer}";
        }

        public Transform GetLayerFather(E_UI_Canvas canvas, E_UI_Layer layer)
        {
            layerParentsDic.TryGetValue(GetLayerKey(canvas, layer), out Transform parent);
            return parent;
        }

        private void OnDisable()
        {
            // GameObject 停用时 Unity 会停止协程，重新启用后必须允许发起新请求。
            if (!gameObject.activeInHierarchy) pendingRequestsDic.Clear();
        }

        private void OnDestroy()
        {
            pendingRequestsDic.Clear();
            if (staticCanvas != null) Destroy(staticCanvas);
            if (dynamicCanvas != null) Destroy(dynamicCanvas);
            if (eventSystem != null) Destroy(eventSystem);
        }

        #endregion

        #region 打开面板

        /// <summary>单实例面板已显示时直接返回该实例，多实例面板每次独立显示。</summary>
        public void ShowPanel<T>(string panelName, E_UI_Canvas targetCanvas,
            E_UI_Layer layer = E_UI_Layer.Mid, UnityAction<T> callback = null) where T : BasePanel
        {
            Transform parent = GetLayerFather(targetCanvas, layer);
            if (string.IsNullOrWhiteSpace(panelName) || parent == null)
            {
                Debug.LogError($"[UI] 无效的面板名或 UI 层级 {panelName} ({targetCanvas}/{layer})");
                return;
            }

            if (!gameObject.activeInHierarchy)
            {
                Debug.LogError("[UI] UIManager 未激活，无法打开面板");
                return;
            }

            var request = new OpenRequest
            {
                panelType = typeof(T),
                parent = parent
            };

            // 队列统一保存 BasePanel，回调时再转回调用方指定的 T。
            if (callback != null)
            {
                request.onShownCallback = panel => callback((T)panel);
            }

            if (pendingRequestsDic.TryGetValue(panelName, out var requests))
            {
                requests.Enqueue(request);
                return;
            }

            BasePanel currentPanel = GetPanel<BasePanel>(panelName);
            if (currentPanel != null && !currentPanel.AllowMultiple)
            {
                InvokeShowCallback(request, currentPanel);
                return;
            }

            requests = new Queue<OpenRequest>();
            requests.Enqueue(request);
            pendingRequestsDic.Add(panelName, requests);
            StartCoroutine(ProcessOpenRequests(panelName, requests));
        }

        private IEnumerator ProcessOpenRequests(string panelName, Queue<OpenRequest> requests)
        {
            BasePanel prefab = null;

            // 回调中也可能关闭或再次打开面板，每次都重新检查队列和实例。
            while (IsCurrentQueue(panelName, requests))
            {
                if (requests.Count == 0)
                {
                    pendingRequestsDic.Remove(panelName);
                    yield break;
                }

                OpenRequest request = requests.Dequeue();

                // 1. 已显示的单实例面板只执行回调，不重复调用 ShowMe。
                BasePanel current = GetPanel<BasePanel>(panelName);
                if (current != null && !current.AllowMultiple)
                {
                    InvokeShowCallback(request, current);
                    continue;
                }

                // 2. 优先复用缓存。没有可用实例时，同一批请求只加载一次预制体。
                BasePanel cached = FindCachedPanel(panelName);
                if (cached == null && prefab == null)
                {
                    string path = "UI/Panels/" + panelName;
                    ResourceRequest load = ResourcesManager.Instance.LoadAssetAsync<GameObject>(path);
                    yield return load;

                    if (!IsCurrentQueue(panelName, requests)) yield break;

                    prefab = GetPanelPrefab(load.asset as GameObject, path);
                    if (prefab == null)
                    {
                        pendingRequestsDic.Remove(panelName);
                        yield break;
                    }
                }

                // 3. 每个请求单独取得实例并显示。
                BasePanel panel = GetOrCreateInstance(request, cached, prefab);
                if (panel == null) continue;
                ShowInstance(panelName, panel, request);
            }
        }

        // 加载期间可能先关闭再重新打开同名面板。旧协程只能处理它自己创建的队列。
        private bool IsCurrentQueue(string panelName, Queue<OpenRequest> requests)
        {
            if (!pendingRequestsDic.TryGetValue(panelName, out var current)) return false;
            if (current != requests) return false;
            return true;
        }

        private static BasePanel GetPanelPrefab(GameObject asset, string path)
        {
            if (asset == null)
            {
                Debug.LogError($"[UI] 找不到面板预制体 {path}");
                return null;
            }

            if (!asset.TryGetComponent<BasePanel>(out var prefab) || !(asset.transform is RectTransform))
            {
                Debug.LogError($"[UI] {path} 根节点需要 BasePanel 和 RectTransform");
                return null;
            }
            return prefab;
        }

        private BasePanel GetOrCreateInstance(OpenRequest request, BasePanel cached, BasePanel prefab)
        {
            if (cached != null)
            {
                if (!CanShowPanel(request, cached)) return null;
                cachedPanelsList.Remove(cached);
                return cached;
            }

            if (!CanShowPanel(request, prefab)) return null;
            return Instantiate(prefab, GetPoolRoot(), false);
        }

        private static bool CanShowPanel(OpenRequest request, BasePanel panel)
        {
            if (panel == null)
            {
                Debug.LogError("[UI] 面板实例为空，无法显示");
                return false;
            }

            if (request.parent == null)
            {
                Debug.LogError($"[UI] 面板 {panel.name} 的目标层级已销毁");
                return false;
            }

            if (!request.panelType.IsInstanceOfType(panel))
            {
                Debug.LogError($"[UI] 面板 {panel.name} 需要 {request.panelType.Name}，实际为 {panel.GetType().Name}");
                return false;
            }
            return true;
        }

        private void ShowInstance(string panelName, BasePanel panel, OpenRequest request)
        {
            // 先设置布局并登记，让 OnEnable 和 ShowMe 都能通过 GetPanel 找到自己。
            panel.gameObject.SetActive(false);
            panel.PanelName = panelName;
            SetPanelTransform((RectTransform)panel.transform, request.parent);
            panel.State = PanelState.Showing;
            visiblePanelsList.Add(panel);

            // OnEnable 和 ShowMe 都可能主动关闭面板。
            panel.gameObject.SetActive(true);
            if (panel == null || panel.State != PanelState.Showing) return;

            try
            {
                panel.ShowMe();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                if (panel != null && panel.State == PanelState.Showing)
                    ClosePanel(panel, PanelCloseMode.Destroy);
                return;
            }

            if (panel == null || panel.State != PanelState.Showing) return;

            panel.State = PanelState.Visible;
            InvokeShowCallback(request, panel);
        }

        private static void SetPanelTransform(RectTransform rect, Transform parent)
        {
            rect.SetParent(parent, false);
            rect.SetAsLastSibling();

            // 根节点铺满目标层，固定尺寸的弹窗内容由子节点控制。
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.localScale = Vector3.one;
            rect.localRotation = Quaternion.identity;
            rect.anchoredPosition3D = Vector3.zero;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }

        private static void InvokeShowCallback(OpenRequest request, BasePanel panel)
        {
            if (!CanShowPanel(request, panel)) return;
            if (panel.transform.parent != request.parent)
            {
                Debug.LogError($"[UI] 面板 {panel.PanelName} 已显示在其他层级");
                return;
            }

            // 单个业务回调出错时，继续处理后续请求。
            try
            {
                request.onShownCallback?.Invoke(panel);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }

        #endregion

        #region 关闭面板

        /// <summary>取消所有同名待处理请求，并关闭最近显示的同名实例。</summary>
        public void HidePanel(string panelName)
        {
            pendingRequestsDic.Remove(panelName);
            HidePanel(GetPanel<BasePanel>(panelName));
        }

        /// <summary>只关闭指定实例。</summary>
        public void HidePanel(BasePanel panel)
        {
            if (panel == null) return;
            ClosePanel(panel, panel.CloseMode);
        }

        /// <summary>按显示顺序关闭最后一个仍在显示的面板。</summary>
        public void HideFinallyShowPanel()
        {
            if (visiblePanelsList.Count == 0) return;

            int lastIndex = visiblePanelsList.Count - 1;
            HidePanel(visiblePanelsList[lastIndex]);
        }

        private void ClosePanel(BasePanel panel, PanelCloseMode mode)
        {
            // 先从显示列表移除，防止 HideMe 再次关闭自己。
            if (!visiblePanelsList.Remove(panel)) return;
            if (!panel.AllowMultiple) pendingRequestsDic.Remove(panel.PanelName);

            panel.State = PanelState.Hiding;
            try
            {
                panel.HideMe();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                mode = PanelCloseMode.Destroy;
            }

            switch (mode)
            {
                case PanelCloseMode.Hide:
                    HidePanelInstance(panel);
                    break;

                case PanelCloseMode.Destroy:
                    DestroyPanel(panel);
                    break;

                case PanelCloseMode.Pool:
                    PoolPanelInstance(panel);
                    break;

                default:
                    Debug.LogWarning($"[UI] 未知的面板关闭模式 {mode}，默认销毁面板");
                    DestroyPanel(panel);
                    break;
            }
        }

        private void HidePanelInstance(BasePanel panel)
        {
            // Hide 保留面板的当前层级，下次打开时仍会重新设置目标层级。
            panel.gameObject.SetActive(false);
            panel.State = PanelState.Hidden;
            cachedPanelsList.Add(panel);
        }

        private void PoolPanelInstance(BasePanel panel)
        {
            // Pool 将面板移到专用节点，避免隐藏面板继续参与当前 UI 层级管理。
            panel.gameObject.SetActive(false);
            panel.transform.SetParent(GetPoolRoot(), false);
            panel.State = PanelState.Hidden;
            cachedPanelsList.Add(panel);
        }

        private static void DestroyPanel(BasePanel panel)
        {
            panel.State = PanelState.Destroyed;
            panel.gameObject.SetActive(false);
            Destroy(panel.gameObject);
        }

        internal void ForgetPanel(BasePanel panel)
        {
            visiblePanelsList.Remove(panel);
            cachedPanelsList.Remove(panel);
        }

        #endregion

        #region 面板查询与缓存

        /// <summary>返回最近显示的同名实例，包括正在执行 ShowMe 的面板。</summary>
        public T GetPanel<T>(string panelName) where T : BasePanel
        {
            for (int i = visiblePanelsList.Count - 1; i >= 0; i--)
            {
                BasePanel panel = visiblePanelsList[i];
                if (panel != null && panel.PanelName == panelName && panel is T match)
                    return match;
            }
            return null;
        }

        /// <summary>按名称优先返回已显示实例的状态。加载期间可能还没有面板实例。</summary>
        public PanelState GetPanelState(string panelName)
        {
            BasePanel panel = GetPanel<BasePanel>(panelName);
            if (panel != null) return panel.State;
            if (pendingRequestsDic.ContainsKey(panelName)) return PanelState.Loading;
            if (FindCachedPanel(panelName) != null) return PanelState.Hidden;
            return PanelState.None;
        }

        private BasePanel FindCachedPanel(string panelName)
        {
            for (int i = cachedPanelsList.Count - 1; i >= 0; i--)
            {
                BasePanel panel = cachedPanelsList[i];
                if (panel != null && panel.PanelName == panelName)
                    return panel;
            }
            return null;
        }

        // 新实例也先创建在未激活的节点下，避免布局之前触发 Awake / OnEnable。
        private Transform GetPoolRoot()
        {
            if (poolRoot != null) return poolRoot;

            var root = new GameObject("UIPanelPool", typeof(RectTransform));
            root.SetActive(false);
            poolRoot = root.transform;
            poolRoot.SetParent(transform, false);
            return poolRoot;
        }

        /// <summary>只释放隐藏和池中的实例，保留正在显示的面板。</summary>
        public void ClearPanelCache()
        {
            foreach (BasePanel panel in cachedPanelsList)
            {
                if (panel != null) DestroyPanel(panel);
            }
            cachedPanelsList.Clear();
        }

        #endregion

        #region 控件事件

        /// <summary>给控件添加拖拽、长按等自定义事件。</summary>
        public static void AddCustomEventListener(UIBehaviour control, EventTriggerType triggerType,
            UnityAction<BaseEventData> callback)
        {
            if (!control.TryGetComponent<EventTrigger>(out var trigger))
                trigger = control.gameObject.AddComponent<EventTrigger>();

            var entry = new EventTrigger.Entry { eventID = triggerType };
            entry.callback.AddListener(callback);
            trigger.triggers.Add(entry);
        }

        #endregion
    }
}
