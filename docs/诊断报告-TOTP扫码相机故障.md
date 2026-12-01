# TOTP 二维码相机故障诊断报告（v1.16-r2 基准）

> 现象：Android 12 实机，编辑条目 → 添加 TOTP → 点「Scan QR code」→ 屏幕闪一下后无反应，不弹权限、不出相机。
> 结论：**确认与《二维码相机故障原因与修复总结.md》中"故障 1"根因完全一致**，v1.16-r2 未修复该缺陷。

## 一、代码证据（v1.16-r2，commit 0130bb8）

### 1. 扫码仍外包给 GMS Google Code Scanner
`src/keepass2android-app/keepass2android-app.csproj:779`
```xml
<PackageReference Include="Xamarin.GooglePlayServices.Code.Scanner" Version="116.1.0.10" ... />
```
GMS 扫码器设计上不申请 CAMERA 运行时权限、由 Google Play services 代管相机，
依赖 ML Kit **动态模块 barcode_ui**（不打包进 APK，首次使用时按需下载）。

### 2. 唯一的可用性检查不充分（`EntryEditActivity.cs:389`）
```csharp
if (GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(_activity) != ConnectionResult.Success)
{ ... return; }
```
只检查"GMS 包是否可用"，不检查 barcode_ui 模块是否就绪。GMS 装了但模块未下载时，检查照样通过。

### 3. 全仓库 0 处模块就绪检查
搜索 `ModuleInstall|EnsureInstalled` 无任何匹配——没有任何 `OptionalModuleManager`/模块预下载与就绪检测逻辑。

### 4. 模块预下载声明仅在 Play 商店安装时生效
`Manifests/AndroidManifest_net.xml:89-90`（nonet/debug 同样存在）：
```xml
android:name="com.google.mlkit.vision.DEPENDENCIES"
android:value="barcode_ui"
```
该 meta-data 仅在**通过 Google Play 安装**时触发模块预下载；**侧载 APK 不触发**。

### 5. 失败路径完全静默（`EntryEditActivity.cs:414-417`）
```csharp
.AddOnFailureListener(new FailureListener((e) =>
{
    Console.WriteLine($"Scan failed: {Util.GetErrorMessage(e)}");  // 只写日志，UI 无任何反馈
}));
```
模块未就绪时 `StartScan()` 抛 `MlKitException: Waiting for barcode_ui module to be available` 之类的失败，
只进 logcat，用户界面毫无提示——正是「点了没反应」。

## 二、与现象的对应关系

| 用户视角现象 | 代码对应 |
| --- | --- |
| 点「Scan QR code」屏幕闪一下 | GMS 扫码器 Activity/对话框短暂启动，随后因模块未就绪失败退出 |
| 之后毫无反应 | 失败回调只 `Console.WriteLine`，无 Toast/对话框/重试 |
| 不弹相机权限 | GMS 代管相机，App 按设计无需申请 CAMERA 运行时权限 |
| 国行/隐私 ROM/无 Play 服务时直接报错 | `IsGooglePlayServicesAvailable` 检查兜底，走另一条可见报错路径 |

高概率触发条件（MD 文档同述）：GMS 存在但 barcode_ui 模块未下载/下载失败、GMS 版本过旧、
无法访问 Google Play、或 APK 为侧载安装。上游 issue #2791、#3055（Android 12，同现象）至今未修。

## 三、排除项（与 MD 一致）

- ❌ 不是缺 CAMERA 权限——补权限修不好（GMS 代管相机）；
- ❌ 不是 Android 12 `exported` 等平台回归；
- ❌ 不是二维码内容校验问题（校验在成功回调内）。

## 四、修复方向（后续阶段实施，与 MD v1.15-qrfix.2 方案一致）

1. **主方案**：引入 bundled ML Kit（模型打包进 APK）+ CameraX 应用内扫码，移除 GMS 扫码路径；
2. **失败可见化**：所有失败路径改 `App.Kp2a.ShowMessage(..., MessageSeverity.Error)`；
3. **兜底**：保留「粘贴 otpauth:// URI」「外部扫码器」入口；
4. 打包注意：禁用 Fast Deployment（`EmbedAssembliesIntoApk=true` 等），避免装机即闪退。

> 本次为纯代码诊断，未改动功能代码，故无测试需要更新；后续修复阶段将按 AGENTS.md 约束补充测试。
