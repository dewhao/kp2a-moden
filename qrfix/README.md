# qrfix — KP2A TOTP 扫码修复（基于 v1.16-r2）

> 基准：keepass2android `v1.16-r2`，commit `0130bb8207e6d95aa65d08331ee105351f2f450c`（见 `BASELINE.txt`）
> 修复问题：Android 12 实机点「Scan QR code」后屏幕闪一下即无反应
> 修复方案：与《二维码相机故障原因与修复总结.md》v1.15-qrfix.2 同路线——
> **bundled ML Kit + CameraX 单流应用内扫码 + 失败可见化 + 粘贴 URI 兜底**

## 目录结构

```
qrfix/
├── BASELINE.txt              # 基准 commit
├── README.md                 # 本文件
├── src/keepass2android-app/  # 修改/新增文件的权威副本（Git 托管，留痕）
│   ├── EntryEditActivity.cs            # 修改：按钮改启 ScanQrActivity + OnActivityResult 回填
│   ├── keepass2android-app.csproj      # 修改：Code.Scanner → bundled ML Kit BarcodeScanning
│   ├── ScanQrActivity.cs               # 新增：应用内扫码活动（核心）
│   ├── Manifests/AndroidManifest_{net,nonet,debug}.xml   # 修改：移除 barcode_ui 动态模块声明
│   └── Resources/{values/strings.xml, layout/scan_qr.xml} # 修改/新增
├── patches/                  # 以上全部改动的 unified diff（a/、b/ 路径可 git apply）
├── tests/run_checks.py       # 静态验证测试套件（35 项断言）
└── build/{apply.sh,restore.sh}  # 构建期覆盖 / 恢复基线脚本
```

## 改动明细

| 文件 | 改动 | 对应根因 |
| --- | --- | --- |
| `keepass2android-app.csproj` | `Xamarin.GooglePlayServices.Code.Scanner` → `Xamarin.Google.MLKit.BarcodeScanning 117.3.0.9`（bundled，模型进 APK，约 +2.4 MB） | 故障1：ML Kit 动态模块 barcode_ui 未就绪 |
| `EntryEditActivity.cs` | 移除 GMS 扫码与 SuccessListener/FailureListener；`totp_scan` 改为 `ScanQrActivity.BeginScan()`；`OnActivityResult` 新增 `RequestCodeScanQr` 分支回填 URI | 故障1：失败回调仅 Console.WriteLine |
| `ScanQrActivity.cs`（新） | CameraX **仅绑 Preview 单流**；轮询 `PreviewView.Bitmap`（350ms）送 bundled ML Kit；`JavaCast<IList>`+`JavaCast<Barcode>` 解析（泛型擦除）；`_busy`+4 秒超时；`qr_status` 状态行；全部失败路径可见；粘贴 otpauth:// 兜底；CameraX 运行时权限 | 故障3/4 的全套预防 |
| `scan_qr.xml`（新） | `implementationMode="compatible"`（TextureView，防黑屏）+ 状态行 + 按钮 | 故障3：SurfaceView 不合成 |
| 3 个 Manifest | 移除 `com.google.mlkit.vision.DEPENDENCIES=barcode_ui`（不再依赖动态模块） | 故障1 |
| `strings.xml` | 新增 8 条英文扫码字符串（其他语言回退英文，可后补翻译） | — |

flavor 语义不变：`NoNet` flavor 仍定义 `NO_QR_SCANNER`，扫码按钮隐藏（`ScanQrActivity.cs` 有同名编译门）。

## 验证（tests/run_checks.py — 全部通过 35/35）

```bash
python qrfix/tests/run_checks.py
```

覆盖：XML 良构 ×6、C# 花括号/预处理配对 ×4、GMS 残留清零、csproj 包替换、
Manifest 清理 ×3、布局字符串/控件 id/布局文件引用、请求码无冲突（37327）。

## 构建

### 方式一：GitHub Actions 自动打包（推荐）

工作流 `.github/workflows/build-apk.yml`：推送代码到 GitHub 后自动克隆上游
v1.16-r2（含子模块）→ 应用 qrfix 覆盖 → 按上游官方 release CI 同款流程
（windows-2022 + JDK17 + .NET 9 + NDK28 + `make apk`）构建**签名 APK**
（含全部 4 种 ABI）。

- 产物：Actions 页面 Artifacts 下载 `KP2A-QRFix-APK`；推 `v*` 标签还会自动创建 GitHub Release；
- 签名：可选配置 Secrets（`ANDROID_KEYSTORE_BASE64` / `ANDROID_KEYSTORE_PASSWORD` /
  `ANDROID_KEY_PASSWORD`，alias 固定 `kp2a`）；未配置时使用 debug 签名，APK 仍可直接安装到手机测试。

### 方式二：本地构建

```bash
# 1. 覆盖修复到基准源码树（可随时 restore 恢复基线，基线克隆保持 pristine）
bash qrfix/build/apply.sh

# 2. 构建（目标框架为 net9.0-android；禁用 Fast Deployment，避免装机即闪退）
cd keepass2android/src/keepass2android-app
dotnet build -c Debug \
  -p:EmbedAssembliesIntoApk=true \
  -p:AndroidFastDeploymentEnabled=false \
  -p:AndroidUseSharedRuntime=false \
  -p:EmbedAssemblies=true

# 3. 构建完成后恢复基线
bash qrfix/build/restore.sh
```

> 输出 APK：`keepass2android/src/keepass2android-app/bin/Debug/net9.0-android/keepass2android.apk`

## 真机验证步骤

1. `adb install -r <apk>`；
2. 编辑条目 → TOTP → Scan QR code → 应出现取景界面（首次询问相机权限）；
3. 底部状态行显示 `Frames: N | detections: M`，对准 otpauth:// 二维码自动回填；
4. 任何异常状态行均有明确文案（`ML Kit error:` / `No preview frames` / `Scanner not responding` 等）；
5. 相机不可用时可点「Paste otpauth:// URI」手动粘贴。

## 已知边界

- 静态验证通过了语法/引用一致性，但 **交叉编译（JNI 绑定 API 名称）与真机行为仍需本地完整构建验证**——
  本环境无 .NET Android SDK，无法产出 APK；
- 新字符串仅英文（默认资源），多语言翻译待补；
- 「外部扫码器」兜底未实现（可后续迭代）。
