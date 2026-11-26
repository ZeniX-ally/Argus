namespace FctAggregator;

/// <summary>
/// 主窗切页用 TabControl：仅本控件开 WS_EX_COMPOSITED，减轻切页闪白。
/// 不套整窗——和 DataGridView 叠在一起会拖慢滚动。
/// </summary>
internal sealed class BufferedTabControl : TabControl
{
    private const int WsExComposited = 0x02000000;
    private const int TcmAdjustRect = 0x1328;

    /// <summary>隐藏系统页签头：切页改由顶部 <see cref="NavBar"/> 驱动，页面内容铺满整个控件。</summary>
    public bool HideHeaders { get; set; }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExComposited;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        // TCM_ADJUSTRECT 返回 1 且不改矩形 = 显示区等于整个客户区（页签头和边框都不占位）
        if (HideHeaders && m.Msg == TcmAdjustRect && !DesignMode)
        {
            m.Result = (IntPtr)1;
            return;
        }
        base.WndProc(ref m);
    }
}
