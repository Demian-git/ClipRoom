using Android.AccessibilityServices;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Views;
using Android.Views.Accessibility;

namespace ClipRoom.Droid;

/// <summary>
/// Optional. Android hides the clipboard from apps in the background, so this notices the moment
/// "copy" is pressed somewhere, takes the focus for an instant with an invisible 1-pixel window, and
/// reads the clipboard then. It asks for no window content.
/// </summary>
[Service(Name = "app.cliproom.AutoShareService", Exported = true, Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE", Label = "@string/auto_share_label")]
[IntentFilter(["android.accessibilityservice.AccessibilityService"])]
[MetaData("android.accessibilityservice", Resource = "@xml/auto_share")]
public class AutoShareService : AccessibilityService
{
    static readonly string[] Words = ["복사", "잘라", "copy", "copied", "cut"];
    readonly Handler main = new(Looper.MainLooper!);
    Peephole? open;

    public static bool IsOn(Context context)
    {
        var enabled = Settings.Secure.GetString(context.ContentResolver, Settings.Secure.EnabledAccessibilityServices) ?? "";
        return enabled.Split(':').Any(s => s.StartsWith(context.PackageName + "/"));
    }

    public override void OnInterrupt() { }

    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
        if (e is null || !Hub.InRoom || Hub.Session.Paused || e.PackageName == PackageName || !MeansCopy(e)) return;
        // The other app writes the clipboard right after the click.
        main.PostDelayed(Look, 200);
    }

    static bool MeansCopy(AccessibilityEvent e)
    {
        // Android 13+ shows its own small preview after every copy. It is a window without any words, unlike
        // the notification shade. Others like it do no harm: nothing is read unless there is a new clip.
        if (e.EventType == EventTypes.WindowStateChanged)
            return e.PackageName == "com.android.systemui" && (e.Text is null or { Count: 0 } || Said(e, "clipboard", "클립보드"));
        return e.EventType == EventTypes.ViewClicked && Said(e, Words);
    }

    static bool Said(AccessibilityEvent e, params string[] words)
    {
        var said = string.Join(' ', (e.Text ?? []).Select(t => t?.ToString()).Append(e.ContentDescription).Append(e.ClassName));
        // Long texts are content, not a button.
        return said.Length < 120 && words.Any(w => said.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    void Look()
    {
        if (open is not null) return;
        var windows = GetSystemService(WindowService).JavaCast<IWindowManager>()!;
        var hole = new Peephole(this);
        void Close()
        {
            if (open != hole) return;
            open = null;
            windows.RemoveViewImmediate(hole);
        }
        hole.Focused += () =>
        {
            Hub.SendClipboard(Hub.Why.Noticed);
            main.Post(Close);
        };
        // AltFocusableIm: the keyboard of the app below stays open.
        var place = new WindowManagerLayoutParams(1, 1, WindowManagerTypes.AccessibilityOverlay,
            WindowManagerFlags.NotTouchable | WindowManagerFlags.AltFocusableIm, Format.Translucent);
        try { windows.AddView(hole, place); } catch (Java.Lang.RuntimeException) { return; }
        open = hole;
        // Normally it is gone within a few frames. This is for when the focus never comes.
        main.PostDelayed(Close, 1500);
    }

    sealed class Peephole(Context context) : View(context)
    {
        public event System.Action? Focused;

        public override void OnWindowFocusChanged(bool hasWindowFocus)
        {
            base.OnWindowFocusChanged(hasWindowFocus);
            if (!hasWindowFocus) return;
            Focused?.Invoke();
            Focused = null;
        }
    }
}
