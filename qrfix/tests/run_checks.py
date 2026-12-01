#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
qrfix 静态验证测试套件（AGENTS.md 约束 2 的落实）。
在无法本地编译 .NET Android 工程时，提供可自动化的回归检查：
  1. 所有改动/新增的 XML 文件均良构
  2. C# 文件花括号平衡、#if/#endif 配对
  3. EntryEditActivity 中不再残留 GMS 扫码代码（注释除外）
  4. csproj 已换用 bundled ML Kit 且移除 GMS Code.Scanner
  5. 三个 Manifest 均已移除 barcode_ui 动态模块声明
  6. 布局引用的字符串资源均存在
  7. ScanQrActivity 引用的控件 id 均存在于布局
  8. 请求码 RequestCodeScanQr 与上游 Intents 常量不冲突
用法: python run_checks.py [仓库根目录，默认上级的上级]
"""
import re
import sys
import glob
import os
import xml.etree.ElementTree as ET

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
APP = os.path.join(ROOT, "qrfix", "src", "keepass2android-app")

passed, failed = 0, 0

def check(name, ok, detail=""):
    global passed, failed
    mark = "PASS" if ok else "FAIL"
    print(f"[{mark}] {name}" + (f"  ({detail})" if detail and not ok else ""))
    if ok: passed += 1
    else: failed += 1

def strip_comments(text):
    # 1) remove string literals FIRST (escape-aware) so that "//" inside
    #    strings like "otpauth://totp/..." is not mistaken for a comment;
    # 2) then remove line and block comments.
    text = re.sub(r'"(?:[^"\\\n]|\\.)*"', '""', text)
    text = re.sub(r"//[^\n]*", "", text)
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    return text

def strip_xml_comments(text):
    return re.sub(r"<!--.*?-->", "", text, flags=re.S)

# 1. XML well-formed
for f in ["Manifests/AndroidManifest_net.xml", "Manifests/AndroidManifest_nonet.xml",
          "Manifests/AndroidManifest_debug.xml", "Resources/values/strings.xml",
          "Resources/layout/scan_qr.xml", "keepass2android-app.csproj"]:
    p = os.path.join(APP, f)
    ok = os.path.exists(p)
    if ok:
        try:
            ET.parse(p); ok = True
        except Exception:
            ok = False
    check(f"XML well-formed: {f}", ok)

# 2. C# brace balance + preprocessor pairing
for f in ["EntryEditActivity.cs", "ScanQrActivity.cs"]:
    src = open(os.path.join(APP, f), encoding="utf-8").read()
    body = strip_comments(src)
    braces = body.count("{") - body.count("}")
    check(f"C# brace balance: {f}", braces == 0, f"delta={braces}")
    n_if = len(re.findall(r"^\s*#if", src, flags=re.M))
    n_endif = len(re.findall(r"^\s*#endif", src, flags=re.M))
    check(f"C# #if/#endif pairing: {f}", n_if == n_endif, f"#if={n_if} #endif={n_endif}")

# 3. no leftover GMS scanner code (comments stripped)
ee = strip_comments(open(os.path.join(APP, "EntryEditActivity.cs"), encoding="utf-8").read())
forbidden = ["GmsBarcodeScanning", "GmsBarcodeScannerOptions", "GoogleApiAvailability",
             "ConnectionResult", "CodeScanner", "IsGooglePlayServicesAvailable",
             "SuccessListener", "FailureListener"]
leftover = [k for k in forbidden if k in ee]
check("EntryEditActivity: no GMS scanner code left", not leftover, f"found={leftover}")
check("EntryEditActivity: launches ScanQrActivity", "ScanQrActivity.BeginScan" in ee
      and "ScanQrActivity.CompleteScan" in ee)

# 4. csproj swap (XML comments stripped so mentions in comments don't count)
csproj = strip_xml_comments(open(os.path.join(APP, "keepass2android-app.csproj"), encoding="utf-8").read())
check("csproj: bundled ML Kit reference present",
      re.search(r'Xamarin\.Google\.MLKit\.BarcodeScanning" Version="\d', csproj) is not None)
check("csproj: GMS Code.Scanner removed", "GooglePlayServices.Code.Scanner" not in csproj)

# 5. manifests cleaned
for f in ["Manifests/AndroidManifest_net.xml", "Manifests/AndroidManifest_nonet.xml",
          "Manifests/AndroidManifest_debug.xml"]:
    m = open(os.path.join(APP, f), encoding="utf-8").read()
    check(f"manifest no barcode_ui: {os.path.basename(f)}", "barcode_ui" not in m)

# 6. layout string resources exist
layout = open(os.path.join(APP, "Resources", "layout", "scan_qr.xml"), encoding="utf-8").read()
strings_src = open(os.path.join(APP, "Resources", "values", "strings.xml"), encoding="utf-8").read()
defined = set(re.findall(r'<string name="([^"]+)"', strings_src))
for ref in re.findall(r'@string/(\w+)', layout):
    check(f"string resource exists: @{string_ref(ref)}".replace("string_ref(", "").replace(")", "") if False else f"string resource exists: @{ref}", ref in defined)

# 7. control ids referenced in ScanQrActivity exist in layout
scan = open(os.path.join(APP, "ScanQrActivity.cs"), encoding="utf-8").read()
for rid in re.findall(r'Resource\.Id\.(\w+)', scan):
    check(f"layout id exists: {rid}", f'@+id/{rid}"' in layout)
for sid in re.findall(r"(?<!Android\.)Resource\.String\.(\w+)", scan):
    check(f"string resource exists: {sid}", sid in defined)
for lid in re.findall(r'Resource\.Layout\.(\w+)', scan):
    check(f"layout file exists: {lid}.xml",
          os.path.exists(os.path.join(APP, "Resources", "layout", lid + ".xml")))

# 8. request code not colliding with upstream Intents constants
intents = open(os.path.join(ROOT, "keepass2android", "src", "keepass2android-app",
                            "intents", "Intents.cs"), encoding="utf-8").read()
upstream_codes = set(int(x) for x in re.findall(r'=\s*(\d{4,6});', intents))
check("RequestCodeScanQr=37327 no collision", 37327 not in upstream_codes)

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
