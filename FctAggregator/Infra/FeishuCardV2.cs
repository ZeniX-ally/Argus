namespace FctAggregator;

/// <summary>
/// 飞书卡片 JSON 2.0 构建原语。v3.60.0 起新卡排版用：标题 + 副标题 + 标题标签（text_tag_list）、
/// 键值格（灰色小标签 + 正文值）、表格（table，单元格走 lark_md 可着色）、彩色文字、分隔线、灰色脚注。
/// </summary>
public static class FeishuCardV2
{
    /// <summary>卡片根。tags = 标题下的小标签（文字, 颜色：red / orange / blue / green / grey …）。</summary>
    public static object Root(string headerTitle, string template, List<object> elements, string? subtitle = null,
        string? bannerImgKey = null, IEnumerable<(string Text, string Color)>? tags = null)
    {
        var header = new Dictionary<string, object>
        {
            ["template"] = template,
            ["title"] = new { tag = "plain_text", content = headerTitle },
        };
        if (!string.IsNullOrEmpty(subtitle))
            header["subtitle"] = new { tag = "plain_text", content = subtitle };
        var tagList = tags?.Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => (object)new
        {
            tag = "text_tag",
            text = new { tag = "plain_text", content = t.Text },
            color = t.Color,
        }).ToList();
        if (tagList is { Count: > 0 }) header["text_tag_list"] = tagList;

        var bodyEls = elements;
        var banner = BannerImg(bannerImgKey);
        if (banner != null)
        {
            bodyEls = new List<object>(elements.Count + 1) { banner };
            bodyEls.AddRange(elements);
            header["padding"] = "12px 16px 0 16px";
        }

        return new
        {
            schema = "2.0",
            config = new { width_mode = "fill" },
            header,
            body = new
            {
                direction = "vertical",
                padding = "12px 16px",
                vertical_spacing = "medium",
                elements = bodyEls,
            },
        };
    }

    public static object? BannerImg(string? imgKey)
    {
        if (string.IsNullOrWhiteSpace(imgKey)) return null;
        return new
        {
            tag = "img",
            img_key = imgKey.Trim(),
            alt = new { tag = "plain_text", content = "" },
            margin = "-12px -16px 0 -16px",
        };
    }

    /// <summary>旧式双列字段：粗体标签换行接值（保留给兼容调用）。</summary>
    public static object FieldRow(params (string label, string value)[] fields)
    {
        var columns = fields.Select(f => (object)new
        {
            tag = "column",
            width = "weighted",
            weight = 1,
            vertical_align = "center",
            elements = new object[] { Md($"**{f.label}**\n{Escape(f.value)}") },
        }).ToArray();

        return new { tag = "column_set", horizontal_spacing = "medium", columns };
    }

    /// <summary>键值格：灰色小标签在上、值在下（值原样放入 markdown，调用方负责转义 / 着色）。big = 值用大一号字。</summary>
    public static object Kv(string label, string valueMd, bool big = false) => big
        ? new { tag = "column_set", horizontal_spacing = "small", columns = new object[] { KvColumn(label, valueMd, true) } }
        : (object)Md($"{Grey(Escape(label))}\n{valueMd}");

    /// <summary>一排等宽键值格（2~3 列）。</summary>
    public static object KvRow(bool big, params (string label, string valueMd)[] fields) => new
    {
        tag = "column_set",
        horizontal_spacing = "medium",
        columns = fields.Select(f => KvColumn(f.label, f.valueMd, big)).ToArray(),
    };

    private static object KvColumn(string label, string valueMd, bool big) => new
    {
        tag = "column",
        width = "weighted",
        weight = 1,
        vertical_align = "top",
        elements = big
            ? new object[] { Md(Grey(Escape(label)), size: "notation"), Md(valueMd, size: "heading") }
            : new object[] { Md($"{Grey(Escape(label))}\n{valueMd}") },
    };

    public sealed record Col(string Key, string Name, string Align = "left", string Width = "auto");

    /// <summary>表格：表头灰底、行高紧凑；单元格是 lark_md（可用 &lt;font color&gt;）。</summary>
    public static object Table(IReadOnlyList<Col> cols, IEnumerable<Dictionary<string, string>> rows, int pageSize = 10) => new
    {
        tag = "table",
        page_size = pageSize,
        row_height = "low",
        freeze_first_column = false,
        header_style = new
        {
            text_align = "left",
            text_size = "normal",
            background_style = "grey",
            text_color = "grey",
            bold = false,
            lines = 1,
        },
        columns = cols.Select(c => new
        {
            name = c.Key,
            display_name = c.Name,
            data_type = "lark_md",
            width = c.Width,
            horizontal_align = c.Align,
        }).ToArray(),
        rows = rows.ToArray(),
    };

    public static object Md(string content, bool heading = false) => Md(content, heading ? "heading" : "normal");

    public static object Md(string content, string size) => new
    {
        tag = "markdown",
        content,
        text_size = size,
    };

    public static object Hr() => new { tag = "hr" };

    public static object Note(string text) => new
    {
        tag = "div",
        text = new { tag = "plain_text", content = text, text_color = "grey", text_size = "notation" },
    };

    /// <summary>彩色文字（markdown）。颜色：red / orange / green / blue / grey。</summary>
    public static string Color(string s, string color) => $"<font color='{color}'>{s}</font>";
    public static string Red(string s) => Color(s, "red");
    public static string Grey(string s) => Color(s, "grey");

    public static string Escape(string? s)
    {
        s ??= "";
        return s.Replace("*", "\\*").Replace("|", "\\|")
                .Replace("[", "\\[").Replace("]", "\\]").Replace("`", "\\`")
                .Replace("<", "&lt;").Replace(">", "&gt;");
    }
}
