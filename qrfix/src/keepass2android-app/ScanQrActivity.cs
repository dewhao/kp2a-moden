// This file is part of Keepass2Android, Copyright 2026 Philipp Crocoll.
//
//   Keepass2Android is free software: you can redistribute it and/or modify
//   it under the terms of the GNU General Public License as published by
//   the Free Software Foundation, either version 3 of the License, or
//   (at your option) any later version.
//
//   Keepass2Android is distributed in the hope that it will be useful,
//   but WITHOUT ANY WARRANTY; without even the implied warranty of
//   MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//   GNU General Public License for more details.
//
//   You should have received a copy of the GNU General Public License
//   along with Keepass2Android.  If not, see <http://www.gnu.org/licenses/>.

// ---------------------------------------------------------------------------
// ScanQrActivity — in-app TOTP QR code scanner (v1.16-qrfix, KP2A modernization)
//
// WHY THIS EXISTS (root cause of the original defect):
// Upstream delegated QR scanning to the GMS "Google Code Scanner"
// (Xamarin.GooglePlayServices.Code.Scanner). That scanner relies on the ML Kit
// *dynamic* module "barcode_ui", which is only pre-downloaded when the app is
// installed through Google Play. On devices where the module is not ready
// (sideloaded APK / no Play access / outdated GMS), StartScan() fails silently —
// the failure listener only wrote to Console.WriteLine, so tapping
// "Scan QR code" just flashed and did nothing (upstream issues #2791, #3055).
//
// FIX STRATEGY:
//  1. Bundled ML Kit: the barcode model is packed INTO the APK
//     (Xamarin.Google.MLKit.BarcodeScanning) — no GMS dependency, no module
//     download, fully offline.
//  2. CameraX with a SINGLE Preview stream. No ImageAnalysis stream: dual-stream
//     binding is known to fail on some Android 12 / OEM ROMs and silently
//     degrade to preview-only (no frames ever decoded).
//  3. Frames are captured by polling PreviewView.Bitmap (~350 ms), i.e. what
//     the user sees is exactly what gets decoded.
//  4. Every failure path is user-visible (status line + error messages).
//     Silent failure is the enemy.
//  5. Fallback: paste an otpauth:// URI manually if the camera is unusable.
// ---------------------------------------------------------------------------

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using AndroidX.Camera.Core;
using AndroidX.Camera.Lifecycle;
using AndroidX.Camera.View;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Google.Android.Material.Dialog;
using System;
using System.Threading;

#if !NO_QR_SCANNER
namespace keepass2android
{
  /// <summary>
  /// Full-screen in-app QR scanner. Scans otpauth:// QR codes using bundled ML Kit
  /// (models inside the APK, no Google Play services involvement) and CameraX
  /// preview. Returns the scanned URI string to the caller as an Intent extra.
  /// </summary>
  [Activity(
      Label = "@string/scan_qr_title",
      ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.Keyboard
                             | ConfigChanges.KeyboardHidden | ConfigChanges.ScreenSize,
      Theme = "@style/Kp2aTheme_BlueNoActionBar")]
  public class ScanQrActivity : LifecycleAwareActivity
  {
    /// <summary>Intent extra carrying the scanned otpauth:// URI on success.</summary>
    public const string ExtraOtpauthUri = "otpauthUri";

    /// <summary>
    /// Request code used when launching this activity from EntryEditActivity.
    /// Distinct from Intents.RequestCodeFileBrowseForBinary (37323) and
    /// Intents.RequestCodeCameraCapture (37325).
    /// </summary>
    public const int RequestCodeScanQr = 37327;

    private const int RequestCodeCameraPermission = 1002;
    private const int PollIntervalMs = 350;   // decode cadence
    private const int BusyTimeoutMs = 4000;   // how long a stuck ML Kit task may block

    private ProcessCameraProvider? _cameraProvider;
    private Xamarin.Google.MLKit.Vision.BarcodeScanning.IBarcodeScannerClient? _scannerClient;
    private Handler _pollHandler = new Handler(Looper.MainLooper);

    // _busy prevents piling up ML Kit tasks when the device is slower than the
    // poll interval; _busySince drives the 4s watchdog that un-sticks the loop
    // if an ML Kit task never completes.
    private bool _busy;
    private long _busySince;

    // live counters surfaced in the status line so failures are never silent
    private int _frameCount;
    private int _detectionCount;
    private int _errorCount;

    private bool _finished;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
      base.OnCreate(savedInstanceState);
      SetContentView(Resource.Layout.scan_qr);

      FindViewById<Button>(Resource.Id.btn_paste_uri)!.Click += (_, _) => ShowPasteUriDialog();
      FindViewById<Button>(Resource.Id.btn_scan_cancel)!.Click += (_, _) =>
      {
        SetResult(Result.Canceled);
        Finish();
      };

      _scannerClient = Xamarin.Google.MLKit.Vision.BarcodeScanning.BarcodeScanning.GetClient(
          new Xamarin.Google.MLKit.Vision.Barcode.Common.BarcodeScannerOptions.Builder()
              .SetBarcodeFormats(Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode.FormatQrCode)
              .Build());

      SetStatus(GetString(Resource.String.scan_qr_status_starting));

      if (ContextCompat.CheckSelfPermission(this, Android.Manifest.Permission.Camera)
          == Permission.Granted)
      {
        StartCamera();
      }
      else
      {
        AndroidX.Core.App.ActivityCompat.RequestPermissions(
            this,
            new[] { Android.Manifest.Permission.Camera },
            RequestCodeCameraPermission);
      }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
      base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
      if (requestCode == RequestCodeCameraPermission)
      {
        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
          StartCamera();
        }
        else
        {
          // Permission denied must never be silent either.
          SetStatus(GetString(Resource.String.camera_permission_required));
          App.Kp2a.ShowMessage(this,
              GetString(Resource.String.camera_permission_required),
              MessageSeverity.Error);
        }
      }
    }

    // -----------------------------------------------------------------
    // Camera setup — SINGLE Preview stream only
    // -----------------------------------------------------------------

    private void StartCamera()
    {
      var future = ProcessCameraProvider.GetInstance(this);
      future.AddListener(
          new Java.Lang.Runnable(() =>
          {
            _cameraProvider = (ProcessCameraProvider)future.Get();

            var previewView = FindViewById<PreviewView>(Resource.Id.qr_camera_preview)!;

            var preview = new Preview.Builder().Build();
            preview.SetSurfaceProvider(new MainThreadExecutor(), previewView.SurfaceProvider);

            try
            {
              _cameraProvider.UnbindAll();
              // IMPORTANT: bind Preview ONLY. Do NOT add an ImageAnalysis use case —
              // dual-stream binding fails on some Android 12/OEM devices (especially
              // with TextureView) and the old code silently degraded to preview-only,
              // i.e. the preview looked perfect but zero frames were ever decoded.
              _cameraProvider.BindToLifecycle(
                  (AndroidX.Lifecycle.ILifecycleOwner)this,
                  new CameraSelector.Builder().RequireLensFacing(CameraSelector.LensFacingBack).Build(),
                  preview);
            }
            catch (Exception ex)
            {
              Kp2aLog.LogUnexpectedError(ex);
              SetStatus($"Camera error: {ex.Message}");
              App.Kp2a.ShowMessage(this, ex.Message ?? "Camera error", MessageSeverity.Error);
              return;
            }

            // Layout uses implementationMode="compatible" (TextureView) so
            // PreviewView.Bitmap works reliably; start polling frames.
            ScheduleNextPoll(0);
          }),
          new MainThreadExecutor());
    }

    // -----------------------------------------------------------------
    // Frame polling: PreviewView.Bitmap -> InputImage -> ML Kit
    // -----------------------------------------------------------------

    private void ScheduleNextPoll(int delayMs)
    {
      if (_finished) return;
      _pollHandler.PostDelayed(PollFrame, delayMs);
    }

    private void PollFrame()
    {
      if (_finished) return;

      var previewView = FindViewById<PreviewView>(Resource.Id.qr_camera_preview);

      if (_busy)
      {
        // Watchdog: if ML Kit never came back within BusyTimeoutMs, un-stick.
        if (Java.Lang.JavaSystem.CurrentTimeMillis() - _busySince > BusyTimeoutMs)
        {
          _busy = false;
          _errorCount++;
          SetStatus(GetString(Resource.String.scan_qr_status_not_responding));
        }
        ScheduleNextPoll(PollIntervalMs);
        return;
      }

      Bitmap? bmp = previewView?.Bitmap;
      if (bmp == null)
      {
        // No frame available (e.g. TextureView not yet rendered).
        SetStatus(GetString(Resource.String.scan_qr_status_no_frames));
        ScheduleNextPoll(PollIntervalMs);
        return;
      }

      _frameCount++;
      _busy = true;
      _busySince = Java.Lang.JavaSystem.CurrentTimeMillis();

      var image = Xamarin.Google.MLKit.Vision.Common.InputImage.FromBitmap(bmp, 0);

      var task = _scannerClient!.Process(image);
      task.AddOnSuccessListener(new MlKitSuccessListener(this, bmp));
      task.AddOnFailureListener(new MlKitFailureListener(this, bmp));
    }

    private void OnMlKitSuccess(Java.Lang.Object? rawResult, Bitmap bmp)
    {
      try
      {
        bmp.Recycle();

        if (_finished) return;
        _busy = false;

        // The success result is a Java List<Barcode> hidden behind a non-generic
        // Java.Lang.Object (runtime type erasure across the JNI boundary).
        // Pattern-matching `is Barcode` does NOT work on these wrappers — we must
        // JavaCast explicitly (this exact bug caused "scans but never reads value").
        if (rawResult is Java.Util.IList list && list.Size() > 0)
        {
          _detectionCount += (int)list.Size();
          for (int i = 0; i < list.Size(); i++)
          {
            var barcode = list.Get(i)?.JavaCast<Xamarin.Google.MLKit.Vision.Barcode.Common.Barcode>();
            var rawValue = barcode?.RawValue?.ToString();
            if (!string.IsNullOrEmpty(rawValue))
            {
              if (rawValue.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
              {
                FinishWithUri(rawValue);
                return;
              }
              // Valid QR, wrong content — tell the user instead of ignoring.
              SetStatus(GetString(Resource.String.scan_qr_status_not_otpauth));
            }
            else
            {
              SetStatus(GetString(Resource.String.scan_qr_status_value_unreadable));
            }
          }
        }
        else
        {
          SetStatus($"Frames: {_frameCount} | detections: {_detectionCount} | errors: {_errorCount}");
        }
      }
      catch (Exception ex)
      {
        _errorCount++;
        SetStatus($"Parse error: {ex.Message}");
        Kp2aLog.LogUnexpectedError(ex);
      }
      finally
      {
        ScheduleNextPoll(PollIntervalMs);
      }
    }

    private void OnMlKitFailure(Java.Lang.Exception? error, Bitmap bmp)
    {
      try
      {
        bmp.Recycle();
        if (_finished) return;
        _busy = false;
        _errorCount++;
        var msg = error?.Message ?? "unknown ML Kit error";
        SetStatus($"ML Kit error: {msg}");
        Kp2aLog.LogUnexpectedError(error ?? new Exception("ML Kit scan failure"));
      }
      finally
      {
        ScheduleNextPoll(PollIntervalMs);
      }
    }

    // -----------------------------------------------------------------
    // Result handling
    // -----------------------------------------------------------------

    private void FinishWithUri(string uri)
    {
      _finished = true;
      _pollHandler.RemoveCallbacks(PollFrame);
      var resultIntent = new Intent();
      resultIntent.PutExtra(ExtraOtpauthUri, uri);
      SetResult(Result.Ok, resultIntent);
      Finish();
    }

    private void ShowPasteUriDialog()
    {
      var input = new EditText(this) { Hint = "otpauth://totp/..." };

      new MaterialAlertDialogBuilder(this)
          .SetTitle(Resource.String.scan_qr_paste_uri)
          .SetView(input)
          .SetPositiveButton(Android.Resource.String.Ok, (_, _) =>
          {
            string uri = input.Text?.Trim() ?? "";
            if (uri.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            {
              FinishWithUri(uri);
            }
            else
            {
              App.Kp2a.ShowMessage(this,
                  GetString(Resource.String.scan_qr_invalid_uri),
                  MessageSeverity.Error);
            }
          })
          .SetNegativeButton(Android.Resource.String.Cancel, (_, _) => { })
          .Show();
    }

    private void SetStatus(string message)
    {
      RunOnUiThread(() =>
      {
        var statusView = FindViewById<TextView>(Resource.Id.qr_status);
        if (statusView != null) statusView.Text = message;
      });
    }

    protected override void OnDestroy()
    {
      _finished = true;
      _pollHandler.RemoveCallbacks(PollFrame);
      _scannerClient?.Close();
      _scannerClient = null;
      _cameraProvider?.UnbindAll();
      base.OnDestroy();
    }

    // -----------------------------------------------------------------
    // Static helpers used by EntryEditActivity to launch the scanner and
    // apply the result to the TOTP dialog (mirrors the CapturePhotoActivity
    // pattern; avoids touching the ExtraEditView class hierarchy).
    // -----------------------------------------------------------------

    /// <summary>Launches the scanner. The dialog/value view are remembered so the
    /// result can be applied from EntryEditActivity.OnActivityResult.</summary>
    public static void BeginScan(global::Android.App.Activity activity, Dialog totpDialog, TextView valueView)
    {
      _pendingDialog = new Java.Lang.Ref.WeakReference(totpDialog);
      _pendingValueView = new Java.Lang.Ref.WeakReference(valueView);
      activity.StartActivityForResult(new Intent(activity, typeof(ScanQrActivity)), RequestCodeScanQr);
    }

    /// <summary>Called from EntryEditActivity.OnActivityResult when the scanner
    /// returns OK. Applies the scanned URI to the remembered TOTP dialog.</summary>
    public static void CompleteScan(string? otpauthUri)
    {
      var dialog = _pendingDialog?.Get() as Dialog;
      var valueView = _pendingValueView?.Get() as TextView;
      _pendingDialog = null;
      _pendingValueView = null;

      if (string.IsNullOrEmpty(otpauthUri) || valueView == null) return;
      valueView.Text = otpauthUri;
      dialog?.Dismiss();
    }

    private static Java.Lang.Ref.WeakReference? _pendingDialog;
    private static Java.Lang.Ref.WeakReference? _pendingValueView;

    // -----------------------------------------------------------------
    // Interop listener wrappers
    // -----------------------------------------------------------------

    private class MlKitSuccessListener : Java.Lang.Object, Android.Gms.Tasks.IOnSuccessListener
    {
      private readonly ScanQrActivity _activity;
      private readonly Bitmap _bmp;

      protected MlKitSuccessListener(IntPtr javaRef, JniHandleOwnership transfer)
          : base(javaRef, transfer) { }

      public MlKitSuccessListener(ScanQrActivity activity, Bitmap bmp)
      {
        _activity = activity;
        _bmp = bmp;
      }

      public void OnSuccess(Java.Lang.Object? result)
      {
        _activity.OnMlKitSuccess(result, _bmp);
      }
    }

    private class MlKitFailureListener : Java.Lang.Object, Android.Gms.Tasks.IOnFailureListener
    {
      private readonly ScanQrActivity _activity;
      private readonly Bitmap _bmp;

      protected MlKitFailureListener(IntPtr javaRef, JniHandleOwnership transfer)
          : base(javaRef, transfer) { }

      public MlKitFailureListener(ScanQrActivity activity, Bitmap bmp)
      {
        _activity = activity;
        _bmp = bmp;
      }

      public void OnFailure(Java.Lang.Exception? error)
      {
        _activity.OnMlKitFailure(error, _bmp);
      }
    }

    /// <summary>Simple IExecutor that always runs on the Android main (UI) thread.</summary>
    private class MainThreadExecutor : Java.Lang.Object, Java.Util.Concurrent.IExecutor
    {
      public void Execute(Java.Lang.IRunnable runnable)
      {
        new Handler(Looper.MainLooper).Post(() => runnable.Run());
      }
    }
  }
}
#endif
