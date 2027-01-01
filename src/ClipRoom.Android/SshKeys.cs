using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using ClipRoom.Core;
using static Android.Views.ViewGroup.LayoutParams;
using Uri = Android.Net.Uri;

namespace ClipRoom.Droid;

/// <summary>
/// Makes an SSH key pair on the phone. The private key lives only in this screen's memory until it is
/// saved to a file the user picks; it is never kept by the app nor sent to the room.
/// </summary>
[Activity(Name = "app.cliproom.SshKeyActivity", Label = "SSH 키 만들기", Exported = false, WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
public class SshKeyActivity : Activity
{
    const int SavePrivate = 1, SavePublic = 2;

    Ui ui = null!;
    SshKeyType type = SshKeyType.Ed25519;
    SshKey? key;
    bool generating, privateSaved, showPassphrase;

    ScrollView scroll = null!;
    LinearLayout form = null!, result = null!, kinds = null!, confirmBlock = null!;
    TextView kindNote = null!, formError = null!, mismatch = null!, showButton = null!;
    EditText comment = null!, passphrase = null!, confirmation = null!;
    Button make = null!;

    TextView resultTitle = null!, resultNote = null!, badge = null!, privateNote = null!, privateFeedback = null!;
    TextView publicText = null!, publicFeedback = null!, fingerprint = null!, howTo = null!;
    Button savePrivate = null!, sendToRoom = null!;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        ui = new Ui(this);
        SetContentView(Build());
        Draw();
    }

    protected override void OnDestroy()
    {
        key?.Forget();
        base.OnDestroy();
    }

    // ---- Layout ----

    View Build()
    {
        var back = ui.IconButton(Resource.Drawable.ic_back, "뒤로", Leave);
        var top = ui.Line(8, back, Ui.Grow(ui.Text("SSH 키 만들기", 17, bold: true)));
        top.SetMinimumHeight(ui.Dp(56));
        top.SetPadding(ui.Dp(8), ui.Dp(4), ui.Dp(8), ui.Dp(4));

        BuildForm();
        BuildResult();
        var pages = ui.Stack(0, form, result);
        pages.SetPadding(ui.Dp(24), ui.Dp(16), ui.Dp(24), ui.Dp(32));
        scroll = new ScrollView(this) { FillViewport = true, VerticalScrollBarEnabled = false };
        scroll.AddView(pages, new ViewGroup.LayoutParams(MatchParent, WrapContent));

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical, FocusableInTouchMode = true, DefaultFocusHighlightEnabled = false };
        root.AddView(top, new LinearLayout.LayoutParams(MatchParent, WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(MatchParent, 0, 1));
        root.SetOnApplyWindowInsetsListener(new MainActivity.Insets());
        return root;
    }

    void BuildForm()
    {
        kinds = ui.Stack(8);
        kindNote = ui.Small("");

        comment = ui.Input("예: my-phone", "이름표");
        comment.ImeOptions = ImeAction.Next;

        passphrase = ui.Input("", "비밀키 암호");
        passphrase.ImeOptions = ImeAction.Next;
        passphrase.TextChanged += (_, _) =>
        {
            Ui.Show(mismatch, false);
            var any = passphrase.Text?.Length > 0;
            if (!any) confirmation.Text = "";
            Ui.Show(confirmBlock, any);
            Ui.Show(showButton, any);
            passphrase.ImeOptions = any ? ImeAction.Next : ImeAction.Done;
        };
        passphrase.EditorAction += (_, e) =>
        {
            e.Handled = true;
            if (!Pressed(e)) return;
            if (confirmBlock.Visibility == ViewStates.Visible) confirmation.RequestFocus(); else Submit();
        };
        showButton = ui.Text("보기", 15, Resource.Color.primary, bold: true);
        showButton.SetPadding(ui.Dp(8), ui.Dp(12), ui.Dp(8), ui.Dp(12));
        showButton.Click += (_, _) => { showPassphrase = !showPassphrase; Mask(); };

        confirmation = ui.Input("", "암호 확인");
        confirmation.ImeOptions = ImeAction.Done;
        confirmation.TextChanged += (_, _) => Ui.Show(mismatch, false);
        confirmation.EditorAction += (_, e) => { e.Handled = true; if (Pressed(e)) Submit(); };
        mismatch = ui.Text("위에 입력한 암호와 다릅니다.", 13, Resource.Color.danger);
        confirmBlock = ui.Stack(8, ui.Label("암호 확인"), confirmation, mismatch);
        Mask();

        make = ui.Button("키 만들기", Ui.Kind.Primary, Submit);
        formError = ui.Text("", 13, Resource.Color.danger);

        var card = ui.Card(ui.Stack(16,
            ui.Stack(8, ui.Label("종류"), kinds, kindNote),
            ui.Stack(8, ui.Label("이름표 (선택)"), comment, ui.Small("공개키 끝에 붙어 어느 기기의 키인지 알려 줍니다.")),
            ui.Stack(8, ui.Label("비밀키 암호 (선택)"), ui.Line(8, Ui.Grow(passphrase), showButton), ui.Small("키를 쓸 때마다 물어봅니다. 잊으면 되찾을 수 없습니다.")),
            confirmBlock));
        card.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));

        form = ui.Stack(24,
            ui.Stack(8, ui.H2("SSH 키 만들기"), ui.Text("키는 이 휴대폰 안에서만 만들어지고, 앱에는 공개키만 남습니다.", 15, Resource.Color.muted)),
            card,
            ui.Stack(8, make, formError));
    }

    void BuildResult()
    {
        resultTitle = ui.H2("");
        resultNote = ui.Text("", 15, Resource.Color.muted);

        badge = ui.Text("", 13, bold: true);
        badge.SetPadding(ui.Dp(8), ui.Dp(4), ui.Dp(8), ui.Dp(4));
        privateNote = ui.Small("");
        savePrivate = ui.Button("", Ui.Kind.Primary, () => Save(SavePrivate), Resource.Drawable.ic_down);
        privateFeedback = ui.Text("", 13);
        var privateCard = ui.Card(ui.Stack(12,
            ui.Line(8, Ui.Grow(ui.Text("비밀키", 17, bold: true)), badge), privateNote, savePrivate, privateFeedback));
        privateCard.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));

        publicText = Mono("");
        publicText.SetMaxLines(5);
        publicText.Ellipsize = TextUtils.TruncateAt.End;
        sendToRoom = ui.Button("방의 기기로 보내기", Ui.Kind.Outline, () => { if (key is not null) Hub.Send(ClipContent.FromText(key.PublicLine)); });
        publicFeedback = ui.Text("", 13);
        fingerprint = ui.Text("", 13, Resource.Color.muted);
        fingerprint.Typeface = Typeface.Monospace;
        fingerprint.SetTextIsSelectable(true);
        var publicCard = ui.Card(ui.Stack(12,
            ui.Stack(4, ui.Text("공개키", 17, bold: true), ui.Small("이 키 형식을 지원하는 서버에 등록하세요. 남에게 보여도 됩니다.")),
            publicText,
            ui.Button("공개키 복사", Ui.Kind.Primary, Copy, Resource.Drawable.ic_copy),
            sendToRoom,
            ui.Line(8, Ui.Grow(ui.Button(".pub 파일 저장", Ui.Kind.Outline, () => Save(SavePublic))), Ui.Grow(ui.Button("공유", Ui.Kind.Outline, Share))),
            publicFeedback,
            ui.Stack(4, ui.Label("지문"), fingerprint)));
        publicCard.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));

        howTo = Mono("");
        var howCard = ui.Card(ui.Stack(8,
            ui.Text("쓰는 방법", 17, bold: true),
            ui.Small("1. 서버의 ~/.ssh/authorized_keys 파일에 공개키를 한 줄로 추가합니다."),
            ui.Small("2. 비밀키 파일을 접속할 기기의 ~/.ssh 폴더에 두고 권한을 바꿔 접속합니다."),
            howTo));
        howCard.SetPadding(ui.Dp(16), ui.Dp(16), ui.Dp(16), ui.Dp(16));

        result = ui.Stack(24, ui.Stack(8, resultTitle, resultNote), privateCard, publicCard, howCard,
            ui.Button("새 키 만들기", Ui.Kind.Outline, Leave));
    }

    /// <summary>A key on a hardware keyboard calls the action twice, down and up: only the first counts.</summary>
    static bool Pressed(TextView.EditorActionEventArgs e) => e.Event is null || e.Event.Action == KeyEventActions.Down;

    TextView Mono(string text)
    {
        var view = ui.Text(text, 13);
        view.Typeface = Typeface.Monospace;
        view.SetTextIsSelectable(true);
        view.Background = ui.Box(Resource.Color.surface2, 8, Resource.Color.line);
        view.SetPadding(ui.Dp(12), ui.Dp(12), ui.Dp(12), ui.Dp(12));
        return view;
    }

    void Mask()
    {
        var kind = InputTypes.ClassText | (showPassphrase ? InputTypes.TextVariationVisiblePassword : InputTypes.TextVariationPassword);
        foreach (var box in new[] { passphrase, confirmation })
        {
            var (at, font) = (box.SelectionEnd, box.Typeface);
            box.InputType = kind;
            // Changing the kind resets the font and the cursor.
            box.Typeface = font;
            if (at >= 0) box.SetSelection(Math.Min(at, box.Text?.Length ?? 0));
        }
        showButton.Text = showPassphrase ? "숨기기" : "보기";
    }

    // ---- Drawing ----

    void Draw()
    {
        Ui.Show(form, key is null);
        Ui.Show(result, key is not null);
        if (key is null)
        {
            kinds.RemoveAllViews();
            Button Choice(SshKeyType kind)
            {
                var button = ui.Button(SshKey.LabelOf(kind), kind == type ? Ui.Kind.Primary : Ui.Kind.Outline, () => { type = kind; Draw(); });
                button.Enabled = !generating;
                return button;
            }
            kinds.AddView(ui.Line(8, Ui.Grow(Choice(SshKeyType.Ed25519)), Ui.Grow(Choice(SshKeyType.Rsa))));
            kinds.AddView(Choice(SshKeyType.MlDsa87P384), new LinearLayout.LayoutParams(MatchParent, WrapContent));
            kindNote.Text = SshKey.DescriptionOf(type);
            foreach (var box in new[] { comment, passphrase, confirmation }) box.Enabled = !generating;
            make.Enabled = !generating;
            make.Text = generating ? "만드는 중…" : "키 만들기";
            Ui.Show(confirmBlock, passphrase.Text?.Length > 0);
            Ui.Show(showButton, passphrase.Text?.Length > 0);
            Ui.Show(formError, formError.Text?.Length > 0);
            return;
        }
        resultTitle.Text = privateSaved ? "키가 준비됐습니다" : "비밀키를 파일로 저장하세요";
        resultNote.Text = $"{key.Label} · {(key.Encrypted ? "암호 있음" : "암호 없음")}";
        badge.Text = privateSaved ? "저장됨" : "저장 전";
        badge.SetTextColor(ui.C(privateSaved ? Resource.Color.positive : Resource.Color.warning));
        badge.Background = ui.Box(privateSaved ? Resource.Color.positive_tint : Resource.Color.warning_tint, 4);
        privateNote.Text = privateSaved
            ? "저장한 파일은 내 기기에만 두고 아무에게도 보내지 마세요."
            : "내 기기에만 두고 아무에게도 보내지 마세요. 앱에는 남지 않으니 지금 저장해야 합니다.";
        savePrivate.Text = privateSaved ? "다른 곳에 한 번 더 저장" : "비밀키 파일 저장";
        publicText.Text = key.PublicLine;
        fingerprint.Text = key.Fingerprint;
        howTo.Text = $"chmod 600 ~/.ssh/{key.FileName}\nssh -i ~/.ssh/{key.FileName} 사용자@서버";
        Ui.Show(sendToRoom, Hub.InRoom);
        Ui.Show(privateFeedback, privateFeedback.Text?.Length > 0);
        Ui.Show(publicFeedback, publicFeedback.Text?.Length > 0);
    }

    static void Tell(TextView view, string text, bool ok)
    {
        view.Text = text;
        view.SetTextColor(new Color(view.Context!.GetColor(ok ? Resource.Color.positive : Resource.Color.danger)));
    }

    // ---- Actions ----

    void Submit()
    {
        if (generating) return;
        if ((passphrase.Text ?? "") != (confirmation.Text ?? ""))
        {
            Ui.Show(mismatch, true);
            confirmation.RequestFocus();
            return;
        }
        HideKeyboard();
        generating = true;
        formError.Text = "";
        Draw();
        var (kind, words, secret) = (type, comment.Text ?? "", passphrase.Text ?? "");
        Task.Run(() =>
        {
            SshKey? made = null;
            string? problem = null;
            try { made = SshKey.Generate(kind, words, secret); }
            catch (Exception e) { problem = $"키를 만들지 못했습니다. 다시 시도하세요. ({e.Message})"; }
            RunOnUiThread(() =>
            {
                generating = false;
                if (IsDestroyed) { made?.Forget(); return; }
                if (made is null) formError.Text = problem;
                else
                {
                    key = made;
                    passphrase.Text = "";
                    confirmation.Text = "";
                    privateFeedback.Text = publicFeedback.Text = "";
                    scroll.ScrollTo(0, 0);
                }
                Draw();
            });
        });
    }

    void Copy()
    {
        if (key is null) return;
        // Marked as ClipRoom's own, so it is not sent to the room unless asked.
        Hub.Put(ClipContent.FromText(key.PublicLine));
        Tell(publicFeedback, "공개키 전체를 복사했습니다.", true);
        Draw();
    }

    void Share()
    {
        if (key is null) return;
        var send = new Intent(Intent.ActionSend).SetType("text/plain").PutExtra(Intent.ExtraText, key.PublicLine);
        StartActivity(Intent.CreateChooser(send, "공개키 공유"));
    }

    /// <summary>Into a file the user picks. octet-stream, so that no extension is added to the name.</summary>
    void Save(int which)
    {
        if (key is null) return;
        var save = new Intent(Intent.ActionCreateDocument).AddCategory(Intent.CategoryOpenable).SetType("application/octet-stream")
            .PutExtra(Intent.ExtraTitle, which == SavePrivate ? key.FileName : key.FileName + ".pub");
        try { StartActivityForResult(save, which); }
        catch (ActivityNotFoundException) { Tell(which == SavePrivate ? privateFeedback : publicFeedback, "파일을 저장할 화면을 열 수 없습니다.", false); Draw(); }
    }

    protected override void OnActivityResult(int request, Result outcome, Intent? data)
    {
        base.OnActivityResult(request, outcome, data);
        if (outcome != Result.Ok || data?.Data is not { } uri || request is not (SavePrivate or SavePublic)) return;
        // Copied now: the key may be thrown away while the file is written.
        var bytes = key is null ? null : request == SavePrivate ? key.PrivateFile.ToArray() : System.Text.Encoding.UTF8.GetBytes(key.PublicLine + "\n");
        var resolver = ApplicationContext!.ContentResolver!;
        Task.Run(() =>
        {
            var (text, ok) = Write(resolver, uri, bytes);
            if (bytes is not null) Array.Clear(bytes);
            RunOnUiThread(() =>
            {
                if (IsDestroyed) return;
                if (key is null) { formError.Text = text; Draw(); return; }
                Tell(request == SavePrivate ? privateFeedback : publicFeedback, text, ok);
                if (ok && request == SavePrivate)
                {
                    privateSaved = true;
                    if (SshPublicKey.Parse(key.PublicLine) is { } made) Hub.Session.AddSshPublicKey(NameOf(resolver, uri), made);
                }
                Draw();
            });
        });
    }

    static (string Text, bool Ok) Write(ContentResolver resolver, Uri uri, byte[]? bytes)
    {
        try
        {
            // The system may end the app while the file screen is open, and the key in memory with it.
            if (bytes is null) throw new IOException("저장하는 사이 앱이 종료되어 키가 사라졌습니다. 새로 만들어 주세요.");
            using (var stream = resolver.OpenOutputStream(uri, "wt") ?? throw new IOException("파일을 열 수 없습니다.")) stream.Write(bytes);
            return ($"{NameOf(resolver, uri)} 파일로 저장했습니다.", true);
        }
        catch (Exception e)
        {
            // No empty file or half a key left behind.
            try { DocumentsContract.DeleteDocument(resolver, uri); } catch (Exception) { }
            return ($"저장하지 못했습니다. {e.Message}".Trim(), false);
        }
    }

    internal static string NameOf(ContentResolver resolver, Uri uri)
    {
        try
        {
            using var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            if (cursor?.MoveToFirst() == true && cursor.GetString(0) is { } name) return name;
        }
        catch (Exception) { }
        return "선택한";
    }

    /// <summary>Back to the form, after asking if the private key was not saved; from the form, out.</summary>
    void Leave()
    {
        if (key is null) { Finish(); return; }
        if (privateSaved) { Discard(); return; }
        new AlertDialog.Builder(this, Android.Resource.Style.ThemeMaterialDialogAlert)
            .SetTitle("비밀키가 아직 저장되지 않았습니다")!
            .SetMessage("지금 나가면 이 키는 사라지고 되찾을 수 없습니다.")!
            .SetPositiveButton("비밀키 파일 저장", (_, _) => Save(SavePrivate))!
            .SetNegativeButton("키 버리기", (_, _) => Discard())!
            .Show();
    }

    void Discard()
    {
        key?.Forget();
        key = null;
        privateSaved = false;
        privateFeedback.Text = publicFeedback.Text = formError.Text = "";
        scroll.ScrollTo(0, 0);
        Draw();
    }

#pragma warning disable CS0672, CA1422 // the old back call still works everywhere
    public override void OnBackPressed() => Leave();
#pragma warning restore CS0672, CA1422

    void HideKeyboard()
    {
        ((InputMethodManager)GetSystemService(InputMethodService)!).HideSoftInputFromWindow(Window!.DecorView.WindowToken, HideSoftInputFlags.None);
        CurrentFocus?.ClearFocus();
    }
}
