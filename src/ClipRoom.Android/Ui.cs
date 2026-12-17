using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Util;
using Android.Views;
using static Android.Views.ViewGroup.LayoutParams;
using Color = Android.Graphics.Color;

namespace ClipRoom.Droid;

/// <summary>Chalk parts as plain Android views. Sizes are the tokens: text 13/15/17/26, space in steps of 4.</summary>
sealed class Ui(Context context)
{
    readonly Typeface regular = context.Resources!.GetFont(Resource.Font.pretendard_regular)!;
    readonly Typeface strong = context.Resources!.GetFont(Resource.Font.pretendard_semibold)!;

    public int Dp(float value) => (int)Math.Round(value * context.Resources!.DisplayMetrics!.Density);
    public Color C(int color) => new(context.GetColor(color));

    public TextView Text(string text, float size = 15, int color = 0, bool bold = false, int lines = 0)
    {
        var view = new TextView(context) { Text = text, Typeface = bold ? strong : regular };
        view.SetTextSize(ComplexUnitType.Sp, size);
        view.SetTextColor(C(color == 0 ? Resource.Color.text : color));
        view.SetIncludeFontPadding(false);
        view.SetLineSpacing(0, size <= 15 ? 1.35f : 1.15f);
        if (lines > 0) { view.SetMaxLines(lines); view.Ellipsize = TextUtils.TruncateAt.End; }
        return view;
    }

    public TextView H2(string text) => Text(text, 26, bold: true);
    public TextView Label(string text) => Text(text, 13, Resource.Color.muted, bold: true);
    public TextView Small(string text) => Text(text, 13, Resource.Color.muted);

    /// <summary>Children below each other, <paramref name="gap"/> apart. Hidden children take no gap.</summary>
    public LinearLayout Stack(float gap, params View[] children)
    {
        var stack = new LinearLayout(context) { Orientation = Android.Widget.Orientation.Vertical };
        Space(stack, gap);
        foreach (var child in children) stack.AddView(child, new LinearLayout.LayoutParams(MatchParent, WrapContent));
        return stack;
    }

    public LinearLayout Line(float gap, params View[] children)
    {
        var line = new LinearLayout(context) { Orientation = Android.Widget.Orientation.Horizontal };
        line.SetGravity(GravityFlags.CenterVertical);
        Space(line, gap);
        foreach (var child in children) line.AddView(child);
        return line;
    }

    void Space(LinearLayout layout, float gap)
    {
        var space = new GradientDrawable();
        space.SetSize(Dp(gap), Dp(gap));
        space.SetColor(Color.Transparent);
        layout.SetDividerDrawable(space);
        layout.ShowDividers = ShowDividers.Middle;
    }

    public static T Grow<T>(T view) where T : View
    {
        view.LayoutParameters = new LinearLayout.LayoutParams(0, WrapContent, 1);
        return view;
    }

    public GradientDrawable Box(int fill, float radius, int line = 0, float width = 1)
    {
        var box = new GradientDrawable();
        box.SetColor(C(fill));
        box.SetCornerRadius(Dp(radius));
        if (line != 0) box.SetStroke(Math.Max(1, Dp(width)), C(line));
        return box;
    }

    Drawable Pressable(Drawable? back, float radius) =>
        new RippleDrawable(ColorStateList.ValueOf(C(Resource.Color.line)), back, Box(Resource.Color.text, radius));

    public LinearLayout Card(params View[] children)
    {
        var card = Stack(0, children);
        card.Background = Box(Resource.Color.surface1, 12, Resource.Color.line);
        card.ClipToOutline = true;
        return card;
    }

    public View Rule()
    {
        var rule = new View(context);
        rule.SetBackgroundColor(C(Resource.Color.line_quiet));
        rule.LayoutParameters = new LinearLayout.LayoutParams(MatchParent, Math.Max(1, Dp(1)));
        return rule;
    }

    public enum Kind { Primary, Outline, Danger }

    public Button Button(string text, Kind kind, Action click, int icon = 0)
    {
        var button = new Button(context) { Text = text, Typeface = kind == Kind.Primary ? strong : regular, StateListAnimator = null };
        button.SetAllCaps(false);
        button.SetTextSize(ComplexUnitType.Sp, 15);
        var ink = kind switch { Kind.Primary => Resource.Color.on_primary, Kind.Danger => Resource.Color.danger, _ => Resource.Color.text };
        button.SetTextColor(new ColorStateList([[-Android.Resource.Attribute.StateEnabled], []], [C(Resource.Color.faint), C(ink)]));
        var off = Box(Resource.Color.surface2, 8, Resource.Color.line_quiet);
        var on = kind == Kind.Primary ? Box(Resource.Color.primary, 8) : Box(Resource.Color.bg, 8, Resource.Color.line);
        var states = new StateListDrawable();
        states.AddState([-Android.Resource.Attribute.StateEnabled], off);
        states.AddState([], on);
        button.Background = Pressable(states, 8);
        button.SetMinHeight(Dp(48));
        button.SetMinimumHeight(Dp(48));
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetPadding(Dp(16), 0, Dp(16), 0);
        if (icon != 0)
        {
            var glyph = context.GetDrawable(icon)!.Mutate();
            glyph.SetTint(C(ink));
            glyph.SetBounds(0, 0, Dp(20), Dp(20));
            // In the text, so that icon and words are centered together.
            var words = new SpannableString("\u00A0\u00A0" + text);
            words.SetSpan(new CenteredIcon(glyph), 0, 1, SpanTypes.ExclusiveExclusive);
            button.TextFormatted = words;
            button.ContentDescription = text;
        }
        button.Click += (_, _) => click();
        return button;
    }

    sealed class CenteredIcon(Drawable icon) : Android.Text.Style.ReplacementSpan
    {
        public override int GetSize(Paint paint, Java.Lang.ICharSequence? text, int start, int end, Paint.FontMetricsInt? fm) => icon.Bounds.Width();

        public override void Draw(Canvas canvas, Java.Lang.ICharSequence? text, int start, int end, float x, int top, int y, int bottom, Paint paint)
        {
            var font = paint.GetFontMetrics()!;
            canvas.Save();
            canvas.Translate(x, y + (font.Ascent + font.Descent) / 2 - icon.Bounds.Height() / 2f);
            icon.Draw(canvas);
            canvas.Restore();
        }
    }

    public ImageView Icon(int icon, float size = 20, int color = 0)
    {
        var view = new ImageView(context) { LayoutParameters = new LinearLayout.LayoutParams(Dp(size), Dp(size)) };
        view.SetImageResource(icon);
        view.ImageTintList = ColorStateList.ValueOf(C(color == 0 ? Resource.Color.muted : color));
        return view;
    }

    public ImageView IconButton(int icon, string name, Action click)
    {
        var view = Icon(icon);
        view.LayoutParameters = new LinearLayout.LayoutParams(Dp(48), Dp(48));
        view.SetPadding(Dp(14), Dp(14), Dp(14), Dp(14));
        view.ContentDescription = name;
        view.Background = Pressable(null, 8);
        view.Click += (_, _) => click();
        return view;
    }

    /// <summary>A QR code. Cameras want dark cells on light, so this is the one light surface.</summary>
    public ImageView Qr(float size)
    {
        var view = new ImageView(context) { LayoutParameters = new LinearLayout.LayoutParams(Dp(size), Dp(size)), Background = Box(Resource.Color.text, 8), ContentDescription = "초대 QR 코드" };
        view.SetPadding(Dp(10), Dp(10), Dp(10), Dp(10));
        view.SetScaleType(ImageView.ScaleType.FitCenter);
        return view;
    }

    public void Fill(ImageView view, bool[,] cells)
    {
        var n = cells.GetLength(0);
        const int cell = 12;
        var bitmap = Bitmap.CreateBitmap(n * cell, n * cell, Bitmap.Config.Argb8888!)!;
        var canvas = new Canvas(bitmap);
        canvas.DrawColor(C(Resource.Color.text));
        var dark = new Paint { Color = C(Resource.Color.on_primary) };
        for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
                if (cells[x, y]) canvas.DrawRect(x * cell, y * cell, (x + 1) * cell, (y + 1) * cell, dark);
        view.SetImageBitmap(bitmap);
    }

    public CheckBox Check(string text, Action<bool> click)
    {
        var box = new CheckBox(context) { Text = text, Typeface = regular };
        box.SetTextSize(ComplexUnitType.Sp, 15);
        box.SetTextColor(C(Resource.Color.text));
        box.SetMinHeight(Dp(48));
        box.Click += (_, _) => click(box.Checked);
        return box;
    }

    public EditText Input(string hint, string name)
    {
        var input = new EditText(context) { Hint = hint, Typeface = regular, ContentDescription = name };
        input.SetTextSize(ComplexUnitType.Sp, 15);
        input.SetTextColor(C(Resource.Color.text));
        input.SetHintTextColor(C(Resource.Color.faint));
        input.SetSingleLine(true);
        input.SetMinHeight(Dp(48));
        input.SetPadding(Dp(12), 0, Dp(12), 0);
        var back = new StateListDrawable();
        back.AddState([Android.Resource.Attribute.StateFocused], Box(Resource.Color.surface2, 8, Resource.Color.primary, 2));
        back.AddState([], Box(Resource.Color.surface2, 8, Resource.Color.line));
        input.Background = back;
        return input;
    }

    /// <summary>A list row: icon, title with a note under it, and something at the end.</summary>
    public LinearLayout Row(View icon, string title, string? note, View? end = null, Action? click = null)
    {
        var words = Grow(Stack(4, Text(title, lines: 1)));
        if (note is not null) words.AddView(Text(note, 13, Resource.Color.muted, lines: 3));
        var row = Line(12, icon, words);
        if (end is not null) row.AddView(end);
        row.SetMinimumHeight(Dp(note is null ? 48 : 56));
        row.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
        if (click is not null)
        {
            row.Background = Pressable(null, 0);
            row.Click += (_, _) => click();
        }
        return row;
    }

    public static void Show(View view, bool on) => view.Visibility = on ? ViewStates.Visible : ViewStates.Gone;
}
