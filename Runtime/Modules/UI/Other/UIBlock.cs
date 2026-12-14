using UnityEngine;
using UnityEngine.UI;

namespace AlicizaX.UI.Runtime
{
    /// <summary>不绘制、只拦截射线的全屏 Graphic。</summary>
    /// <remarks>
    /// GraphicRaycaster 要读 canvasRenderer.cull 和 depth，而 Graphic 基类只要求 RectTransform（com.unity.ugui 1.0.0 起），
    /// CanvasRenderer 由 Image/RawImage/Text 各自声明。必须自己声明：否则编辑器里抛 MissingComponentException，真机上则等到首次射线才临时补挂，depth 为 -1 时会漏挡。
    /// </remarks>
    [RequireComponent(typeof(CanvasRenderer))]
    public class UIBlock : Graphic
    {
        public override bool raycastTarget
        {
            get => true;
            set { }
        }

        public override Texture mainTexture => null;

        public override Material materialForRendering => null;

        protected override void OnPopulateMesh(VertexHelper vh) => vh.Clear();

        public override void SetAllDirty() { }

        public override void SetLayoutDirty() { }

        public override void SetVerticesDirty() { }

        public override void SetMaterialDirty() { }
    }
}
