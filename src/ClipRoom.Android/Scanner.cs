using Android.Content;
using Android.Gms.Tasks;
using ClipRoom.Core;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using Xamarin.Google.MLKit.Vision.CodeScanner;

namespace ClipRoom.Droid;

/// <summary>The QR scanner of Google Play services: it runs outside this app, which so needs no camera permission.</summary>
static class Scanner
{
    public static void Scan(Context context, Action<Ticket> found)
    {
        var options = new GmsBarcodeScannerOptions.Builder().SetBarcodeFormats(Barcode.FormatQrCode).EnableAutoZoom().Build();
        GmsBarcodeScanning.GetClient(context, options).StartScan()
            .AddOnSuccessListener(new Done(result =>
            {
                if (Ticket.Parse((result as Barcode)?.RawValue) is { } ticket) found(ticket);
                else Hub.Say("ClipRoom 초대 QR이 아닙니다");
            }))
            .AddOnFailureListener(new Failed(() => Hub.Say("이 기기에서는 QR 스캐너를 쓸 수 없습니다. 목록에서 방을 골라 코드를 입력해 주세요")));
    }

    sealed class Done(Action<Java.Lang.Object?> then) : Java.Lang.Object, IOnSuccessListener
    {
        public void OnSuccess(Java.Lang.Object? result) => then(result);
    }

    sealed class Failed(Action then) : Java.Lang.Object, IOnFailureListener
    {
        public void OnFailure(Java.Lang.Exception e) => then();
    }
}
