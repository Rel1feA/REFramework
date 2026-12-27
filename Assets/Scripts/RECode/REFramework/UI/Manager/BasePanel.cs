using UnityEngine;

namespace RECode.REFramework
{
    public enum PanelState
    {
        None,
        Loading,
        Showing,
        Visible,
        Hiding,
        Hidden,
        Destroyed
    }

    public enum PanelCloseMode
    {
        Hide,
        Destroy,
        Pool
    }

    [DisallowMultipleComponent]
    [RequireComponent(typeof(RectTransform))]
    public class BasePanel : MonoBehaviour
    {
        [Header("面板配置")]
        [SerializeField, Tooltip("允许同时打开多个同名面板")]
        private bool allowMultiple;

        [SerializeField, Tooltip("Hide 保留在原层级，Destroy 销毁，Pool 回收到 UI 对象池")]
        private PanelCloseMode closeMode = PanelCloseMode.Destroy;

        public bool AllowMultiple => allowMultiple;
        public PanelCloseMode CloseMode => closeMode;
        public PanelState State { get; internal set; }
        public string PanelName { get; internal set; }

        /// <summary>只关闭当前实例。实际隐藏、销毁或回收由 UIManager 处理。</summary>
        public void Close()
        {
            if (UIManager.Instance != null) UIManager.Instance.HidePanel(this);
        }

        /// <summary>每次显示时调用。控件引用建议在子类 Awake() 中完成一次性绑定。</summary>
        public virtual void ShowMe() { }

        /// <summary>每次关闭时调用，用于清理本次显示的订阅与动画。</summary>
        public virtual void HideMe() { }

        protected virtual void OnDestroy()
        {
            State = PanelState.Destroyed;
            if (UIManager.Instance != null) UIManager.Instance.ForgetPanel(this);
        }
    }
}
