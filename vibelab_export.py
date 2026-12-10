#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""VibeLab Unity -> Android Gradle 导出 + IL2CPP 预编译流水线。

把 Export.md（v1.5）定义的流程做成可重复执行的脚本：
导出 Android Gradle 工程 -> 自检 -> staging 副本 -> IL2CPP 预编译 -> 验证
-> 瘦身 -> 清理 -> 本机终验 -> 写清单 -> 带 journal 交换。

用法：
  python vibelab_export.py --project F:/Work/CoffeeXR/RoomKarting \
                           --out F:/Work/CoffeeXR/RoomKarting-Export-v3 --all

  python vibelab_export.py ... --from prebuild     # 从某步续跑
  python vibelab_export.py ... --only check        # 只跑某步
  python vibelab_export.py ... --policy enforce    # 16KB 对齐改为硬失败

前置：Unity 必须关闭（batchmode 独占工程）；工程内需有 Assets/Editor/VibeLabExport.cs。
"""

import argparse
import datetime
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import uuid
import zipfile
from pathlib import Path

# Windows 控制台默认 GBK，输出符号（⚠ ✅）会炸，统一改 UTF-8
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

# ---------------------------------------------------------------- 平台矩阵
TARGET_SDK_ALLOWED = [35, 36]
UNITY_MIN_MAJOR = 6000
NDK_VERSION = "27.2.12479018"
CMAKE_VERSION = "3.22.1"
JDK_MAJOR = 17
GRADLE_DISTRIBUTION_HOST = "services.gradle.org"
DEFAULT_PAGE_SIZE_POLICY = "warn"

STEPS = [
    "check", "baseline", "export", "selfcheck", "staging", "prebuild",
    "verify", "slim", "cleanup", "finalbuild", "manifest", "swap",
]

STUB_REL = "Assets/Editor/VibeLabExport.cs"
RUNTIME_EXT = ".so"
ABI = "arm64-v8a"


# ---------------------------------------------------------------- 基础设施
class Ctx:
    def __init__(self, project, out, work, policy):
        self.project = Path(project).resolve()
        self.out = Path(out).resolve()
        self.work = Path(work).resolve()
        self.policy = policy
        self.state_path = self.work / "state.json"
        self.state = self._load_state()
        self.editor_root = None
        self.unity_exe = None
        self.props = {}
        self.lock_dir = self.out.parent / ".vibelab-lock"

    # -- state
    def _load_state(self):
        try:
            return json.loads(self.state_path.read_text(encoding="utf-8"))
        except Exception:
            return {}

    def save(self):
        self.state_path.parent.mkdir(parents=True, exist_ok=True)
        tmp = self.state_path.with_suffix(".tmp")
        tmp.write_text(json.dumps(self.state, indent=2, ensure_ascii=False), encoding="utf-8")
        os.replace(tmp, self.state_path)

    def data(self, step):
        return self.state.setdefault(step, {})

    # -- paths
    @property
    def staging(self):
        return Path(str(self.out) + ".vibelab-staging")

    @property
    def old(self):
        return Path(str(self.out) + ".vibelab-old")

    @property
    def fingerprint_file(self):
        return self.out.parent / (self.out.name + ".fingerprint.txt")

    @property
    def journal(self):
        return self.out.parent / (".vibelab-swap-%s.json" % self.state.get("swap_uuid", "?")) \
            if self.state.get("swap_uuid") else None

    def log_path(self, name):
        self.work.mkdir(parents=True, exist_ok=True)
        return self.work / (name + ".log")

    # -- toolchain paths (filled by selfcheck)
    def android_dir(self):
        return self.editor_root / "Editor" / "Data" / "PlaybackEngines" / "AndroidPlayer"

    def sdk_dir(self):
        return Path(self.props["unity.androidSdkPath"])

    def ndk_dir(self):
        return Path(self.props["unity.androidNdkPath"])

    def jdk_dir(self):
        return Path(self.props["unity.jdkPath"])


def log(msg):
    print(msg, flush=True)


def die(step, msg, detail=None):
    log("")
    log("【暂停】%s ：%s" % (step, msg))
    if detail:
        log(str(detail)[-4000:])
    log("")
    log("工程当前状态：原工程未被触碰（交换阶段之前失败）。")
    sys.exit(1)


def run(cmd, cwd=None, env=None, logfile=None, append=False):
    """执行命令，输出写日志文件并返回 (rc, text)。"""
    cmd = [str(c) for c in cmd]
    log("  $ " + " ".join('"%s"' % c if " " in c else c for c in cmd))
    full_env = os.environ.copy()
    if env:
        full_env.update({k: str(v) for k, v in env.items()})
    proc = subprocess.run(cmd, cwd=str(cwd) if cwd else None, env=full_env,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace")
    if logfile:
        mode = "a" if append else "w"
        Path(logfile).parent.mkdir(parents=True, exist_ok=True)
        with open(logfile, mode, encoding="utf-8") as fh:
            fh.write("$ " + " ".join(cmd) + "\n" + proc.stdout + "\n")
    return proc.returncode, proc.stdout


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def fingerprint(root):
    """相对路径 -> (size, sha256)，按 LC_ALL=C 字节序排序。"""
    root = Path(root)
    items = []
    for p in root.rglob("*"):
        if p.is_file():
            items.append((p.relative_to(root).as_posix(), p))
    items.sort(key=lambda kv: kv[0].encode("utf-8"))
    return {rel: (p.stat().st_size, sha256_file(p)) for rel, p in items}


def write_fingerprint_file(fp, path):
    with open(path, "w", encoding="utf-8", newline="\n") as fh:
        for rel in sorted(fp, key=lambda s: s.encode("utf-8")):
            size, digest = fp[rel]
            fh.write("%s\t%d\t%s\n" % (rel, size, digest))


def diff_fingerprint(a, b):
    out = []
    for rel in sorted(set(a) | set(b), key=lambda s: s.encode("utf-8")):
        if rel not in b:
            out.append("删除 %s" % rel)
        elif rel not in a:
            out.append("新增 %s" % rel)
        elif a[rel] != b[rel]:
            out.append("改写 %s（%d -> %d 字节）" % (rel, a[rel][0], b[rel][0]))
    return out


def rmtree(path):
    p = Path(path)
    if p.exists():
        shutil.rmtree(p, ignore_errors=False)


def read(path):
    return Path(path).read_text(encoding="utf-8", errors="replace")


# ---------------------------------------------------------------- 工具链发现
def find_unity(version):
    candidates = []
    secondary = Path(os.environ.get("APPDATA", "")) / "UnityHub" / "secondaryInstallPath.json"
    if secondary.is_file():
        try:
            base = json.loads(read(secondary)).strip().strip('"')
            candidates.append(Path(base) / version / "Editor" / "Unity.exe")
        except Exception:
            pass
    candidates += [
        Path("C:/Program Files/Unity/Hub/Editor") / version / "Editor" / "Unity.exe",
        Path("C:/Program Files/Unity") / version / "Editor" / "Unity.exe",
        Path("D:/Program Files/Unity/Hub/Editor") / version / "Editor" / "Unity.exe",
        Path("D:/Program Files/Unity") / version / "Editor" / "Unity.exe",
    ]
    for c in candidates:
        if c.is_file():
            return c
    return None


def unity_running():
    try:
        rc, out = run(["tasklist"])
        return [l.split()[0] for l in out.splitlines() if l.lower().startswith("unity.exe")]
    except Exception:
        return []


GRADLE_LAUNCHER = re.compile(r"gradle-launcher-([0-9][0-9.]*)\.jar$")


def gradle_launcher(ctx):
    lib = ctx.android_dir() / "Tools" / "gradle" / "lib"
    jars = [p for p in lib.glob("gradle-launcher-*.jar") if GRADLE_LAUNCHER.search(p.name)]
    if not jars:
        return None, None
    jars.sort(key=lambda p: p.name)
    jar = jars[-1]
    return jar, GRADLE_LAUNCHER.search(jar.name).group(1)


def gradle(ctx, args, cwd, logfile_extra=""):
    jar, ver = gradle_launcher(ctx)
    if not jar:
        die("gradle", "找不到 Unity 自带 gradle-launcher")
    java = ctx.jdk_dir() / "bin" / "java.exe"
    env = {
        "JAVA_HOME": str(ctx.jdk_dir()),
        "ANDROID_HOME": str(ctx.sdk_dir()),
        "ANDROID_SDK_ROOT": str(ctx.sdk_dir()),
    }
    cmd = [java, "-cp", jar, "org.gradle.launcher.GradleMain"] + list(args) + \
          ["--console=plain", "--no-daemon"]
    return run(cmd, cwd=cwd, env=env, logfile=logfile_extra or None)


def readelf(ctx, args):
    ndk = ctx.ndk_dir() / "toolchains" / "llvm" / "prebuilt" / "windows-x86_64" / "bin" / "llvm-readelf.exe"
    rc, out = run([ndk] + list(args))
    return out if rc == 0 else ""


def load_alignments(ctx, so_path):
    out = readelf(ctx, ["-l", str(so_path)])
    aligns = []
    for line in out.splitlines():
        parts = line.split()
        if parts and parts[0] == "LOAD":
            aligns.append(parts[-1])
    return sorted(set(aligns))


def elf_header(ctx, so_path):
    out = readelf(ctx, ["-h", str(so_path)])
    info = {}
    for key in ("Class", "Type", "Machine"):
        m = re.search(r"\b%s:\s*(\S+)" % key, out)
        info[key] = m.group(1) if m else ""
    return info


def note_android_ident(ctx, so_path):
    """解析 .note.android.ident：返回 (api, release_name, build_number)。"""
    out = readelf(ctx, ["-x", ".note.android.ident", str(so_path)])
    data = bytearray()
    for line in out.splitlines():
        m = re.match(r"^0x[0-9a-f]+\s+((?:[0-9a-f]{8}\s+){1,4})", line)
        if not m:
            continue
        for word in m.group(1).split():
            data += bytes.fromhex(word)
    idx = data.find(b"Android\x00")
    if idx < 0:
        return None
    desc = data[idx + 8:]
    api = struct.unpack("<I", desc[0:4])[0]
    release = desc[4:68].split(b"\x00")[0].decode("ascii", "replace")
    build = desc[68:132].split(b"\x00")[0].decode("ascii", "replace")
    return api, release, build


# ---------------------------------------------------------------- 步骤
def step_check(ctx):
    log("[check] 只读检查")
    if not (ctx.project / "ProjectSettings" / "ProjectVersion.txt").is_file():
        die("check", "工程根目录不含 ProjectSettings/ProjectVersion.txt：%s" % ctx.project)

    m = re.search(r"m_EditorVersion:\s*(\S+)", read(ctx.project / "ProjectSettings" / "ProjectVersion.txt"))
    version = m.group(1) if m else ""
    ctx.data("check")["unity_version"] = version
    if int(version.split(".")[0]) < UNITY_MIN_MAJOR:
        die("check", "Unity 版本 %s 低于 %d" % (version, UNITY_MIN_MAJOR))
    log("  Unity 版本：%s" % version)

    exe = find_unity(version)
    if not exe:
        die("check", "找不到与 %s 完全一致的 Unity Editor（已装版本不一致时需要你先决定）" % version)
    ctx.unity_exe = exe
    ctx.editor_root = exe.parent.parent
    ctx.data("check")["unity_exe"] = str(exe)
    log("  Editor：%s" % exe)

    ap = ctx.android_dir()
    missing = [n for n in ("SDK", "NDK", "OpenJDK") if not (ap / n).is_dir()]
    if missing:
        die("check", "Android Build Support 缺子模块：%s" % ", ".join(missing))
    log("  Android SDK / NDK / OpenJDK：齐备")

    # Player Settings
    ps = read(ctx.project / "ProjectSettings" / "ProjectSettings.asset")
    checks = {}

    m = re.search(r"scriptingBackend:\s*\n\s*Android:\s*(\d+)", ps)
    checks["scriptingBackend"] = m.group(1) if m else None
    if checks["scriptingBackend"] != "1":
        die("check", "Scripting Backend 不是 IL2CPP（scriptingBackend.Android=%s）" % checks["scriptingBackend"])

    for key, pat in (
        ("AndroidTargetArchitectures", r"AndroidTargetArchitectures:\s*(\d+)"),
        ("AndroidTargetSdkVersion", r"AndroidTargetSdkVersion:\s*(\d+)"),
        ("AndroidMinSdkVersion", r"AndroidMinSdkVersion:\s*(\d+)"),
        ("androidApplicationEntry", r"androidApplicationEntry:\s*(\d+)"),
        ("androidUseCustomKeystore", r"androidUseCustomKeystore:\s*(\d+)"),
        ("useCustomMainManifest", r"useCustomMainManifest:\s*(\d+)"),
        ("bundleVersion", r"\n  bundleVersion:\s*(\S+)"),
        ("AndroidBundleVersionCode", r"AndroidBundleVersionCode:\s*(\d+)"),
    ):
        m = re.search(pat, ps)
        checks[key] = m.group(1) if m else None

    m = re.search(r"applicationIdentifier:\s*\n\s*Android:\s*(\S+)", ps)
    checks["applicationIdentifier.Android"] = m.group(1) if m else None

    if checks["AndroidTargetArchitectures"] != "2":
        die("check", "Target Architectures 不是仅 ARM64（= %s）" % checks["AndroidTargetArchitectures"])
    if checks["AndroidTargetSdkVersion"] not in ("0", *[str(v) for v in TARGET_SDK_ALLOWED]):
        die("check", "Target API Level = %s，不在允许集合 %s" % (checks["AndroidTargetSdkVersion"], TARGET_SDK_ALLOWED))
    if checks["androidUseCustomKeystore"] != "0":
        die("check", "Custom Keystore 为开启（androidUseCustomKeystore=%s）" % checks["androidUseCustomKeystore"])
    app_id = checks["applicationIdentifier.Android"] or ""
    if re.search(r"UnityTechnologies|DefaultCompany|template", app_id, re.I):
        die("check", "包名像模板默认值：%s" % app_id)
    log("  包名：%s，versionName=%s，versionCode=%s" % (app_id, checks["bundleVersion"], checks["AndroidBundleVersionCode"]))
    log("  minSdk=%s，appEntry=%s，customKeystore=%s" %
        (checks["AndroidMinSdkVersion"], checks["androidApplicationEntry"], checks["androidUseCustomKeystore"]))
    ctx.data("check")["player_settings"] = checks

    # 场景
    ebs = read(ctx.project / "ProjectSettings" / "EditorBuildSettings.asset")
    scenes = re.findall(r"enabled:\s*(\d+)\s*\n\s*path:\s*(\S+)", ebs)
    enabled = [p for flag, p in scenes if flag == "1"]
    if not enabled:
        die("check", "EditorBuildSettings 里没有启用的场景")
    log("  启用场景：%s" % ", ".join(enabled))

    # 包依赖
    manifest_path = ctx.project / "Packages" / "manifest.json"
    warnings = []
    if manifest_path.is_file():
        deps = json.loads(read(manifest_path)).get("dependencies", {})
        for name, spec in deps.items():
            if isinstance(spec, str) and spec.startswith("file:"):
                rel = spec[len("file:"):]
                target = (ctx.project / "Packages" / rel).resolve()
                if not (target / "package.json").is_file():
                    die("check", "file: 依赖无法解析：%s -> %s" % (name, target))
                if not str(target).startswith(str(ctx.project)):
                    warnings.append("file: 依赖在工程外：%s -> %s" % (name, target))
            elif isinstance(spec, str) and "#" in spec and ("git" in spec or "github.com" in spec):
                warnings.append("git 分支依赖（导出结果随拉取时间变化）：%s %s" % (name, spec))

    # 构建入口
    entries = []
    for pattern in ("BuildPipeline.BuildPlayer", "IPreprocessBuildWithReport",
                    "IPostprocessBuildWithReport", "IPostGenerateGradleAndroidProject",
                    "BuildPipeline.BuildAssetBundles"):
        for p in (ctx.project / "Assets").rglob("*.cs"):
            try:
                if pattern in read(p):
                    entries.append("%s（%s）" % (p.relative_to(ctx.project).as_posix(), pattern))
            except Exception:
                pass
    ctx.data("check")["build_entries"] = sorted(set(entries))
    ctx.data("check")["warnings"] = warnings
    for w in warnings:
        log("  ⚠ %s" % w)
    for e in sorted(set(entries)):
        log("  构建入口（不执行）：%s" % e)

    # 导出目录
    if ctx.out.exists() and any(ctx.out.iterdir()):
        if not (ctx.out / "unityLibrary" / "src" / "main" / "Il2CppOutputProject").is_dir() \
                and (ctx.out / ".vibelab-prebuilt.json").is_file():
            log("  导出目录已是可提交状态（含 .vibelab-prebuilt.json，无 Il2CppOutputProject），无需重跑")
            sys.exit(0)
        die("check", "导出目录非空：%s（硬性规则 B：必须空目录，不要覆盖导出）" % ctx.out)

    # Unity 进程
    running = unity_running()
    if running:
        die("check", "有 Unity.exe 正在运行（%d 个），batchmode 独占工程，请先关闭" % len(running))
    log("  当前无 Unity 进程")

    # 磁盘
    anchor = ctx.out.parent if ctx.out.parent.exists() else ctx.out.anchor
    free = shutil.disk_usage(str(anchor)).free
    log("  可用磁盘：%.1f GB" % (free / 1024 ** 3))
    if free < 15 * 1024 ** 3:
        die("check", "可用磁盘不足 15 GB：%.1f GB" % (free / 1024 ** 3))

    log("  check 通过")


def step_baseline(ctx):
    log("[baseline] 记录源工程基线（Assets / Packages / ProjectSettings）")
    dirs = ["Assets", "Packages", "ProjectSettings"]
    fp = {}
    for d in dirs:
        base = ctx.project / d
        if not base.exists():
            continue
        for p in base.rglob("*"):
            if p.is_file():
                rel = p.relative_to(ctx.project).as_posix()
                fp[rel] = (p.stat().st_size, sha256_file(p))
    ctx.data("baseline")["fingerprint"] = {k: list(v) for k, v in fp.items()}
    ctx.save()
    log("  记录 %d 个文件" % len(fp))

    copy_root = ctx.work / "baseline-copy"
    if copy_root.exists():
        rmtree(copy_root)
    copy_root.mkdir(parents=True)
    for d in dirs:
        src = ctx.project / d
        if src.exists():
            shutil.copytree(src, copy_root / d)
    write_fingerprint_file({k: tuple(v) for k, v in fp.items()}, ctx.work / "baseline.txt")
    log("  原样副本：%s" % copy_root)


def step_export(ctx):
    log("[export] 方式 B：batchmode 导出 Android Gradle 工程")
    version = ctx.data("check")["unity_version"]
    ctx.unity_exe = Path(ctx.data("check")["unity_exe"])
    ctx.editor_root = ctx.unity_exe.parent.parent

    stub = ctx.project / STUB_REL
    if not stub.is_file():
        die("export", "缺 %s（常驻导出桩应随工程提交）" % STUB_REL)

    ctx.out.parent.mkdir(parents=True, exist_ok=True)
    if ctx.out.exists() and any(ctx.out.iterdir()):
        die("export", "导出目录非空：%s" % ctx.out)
    ctx.out.mkdir(parents=True, exist_ok=True)

    before = {k: tuple(v) for k, v in ctx.data("baseline")["fingerprint"].items()}
    logf = ctx.log_path("unity-export")
    env = {"VIBELAB_EXPORT_DIR": str(ctx.out)}
    rc, out = run([ctx.unity_exe, "-batchmode", "-nographics", "-quit",
                   "-projectPath", ctx.project, "-buildTarget", "Android",
                   "-executeMethod", "VibeLabExport.Run", "-logFile", logf],
                  env=env)
    # -logFile <path> 时 Unity 把日志写文件而不是 stdout，判定必须读日志文件
    try:
        unity_log = logf.read_text(encoding="utf-8", errors="replace")
    except Exception:
        unity_log = ""
    proc_out = out + "\n" + unity_log
    if rc == 198 or "No valid Unity Editor license found" in proc_out:
        die("export", "Unity 许可证无效（退出码 %d），请在 Unity Hub 重新登录" % rc)
    if rc != 0 or "VibeLabExport result=Succeeded" not in proc_out:
        tail = "\n".join([l for l in proc_out.splitlines() if "error CS" in l or "Build failed" in l][:20])
        die("export", "导出失败（退出码 %d）" % rc, tail or proc_out[-3000:])

    # 基线复核
    after = {}
    for d in ("Assets", "Packages", "ProjectSettings"):
        base = ctx.project / d
        if not base.exists():
            continue
        for p in base.rglob("*"):
            if p.is_file():
                after[p.relative_to(ctx.project).as_posix()] = (p.stat().st_size, sha256_file(p))
    changes = diff_fingerprint(before, after)
    ctx.data("export")["unity_rewrites"] = changes
    for c in changes:
        log("  Unity 自动改写：%s" % c)
    log("  导出完成：%s" % ctx.out)


def parse_properties(path):
    props = {}
    for line in read(path).splitlines():
        if "=" in line and not line.strip().startswith("#"):
            k, v = line.split("=", 1)
            props[k.strip()] = v.strip()
    return props


def step_selfcheck(ctx):
    log("[selfcheck] 导出产物自检")
    out = ctx.out
    required = ["build.gradle", "settings.gradle", "gradle.properties",
                "gradle/wrapper/gradle-wrapper.properties", "launcher/build.gradle",
                "unityLibrary/build.gradle", "shared/keepUnitySymbols.gradle",
                "unityLibrary/src/main/AndroidManifest.xml"]
    missing = [r for r in required if not (out / r).is_file()]
    if missing:
        die("selfcheck", "缺必需文件：%s" % ", ".join(missing))
    required_dirs = ["launcher", "unityLibrary/src/main/assets", "unityLibrary/src/main/java"]
    missing = [d for d in required_dirs if not (out / d).is_dir()]
    if missing:
        die("selfcheck", "缺必需目录：%s" % ", ".join(missing))
    log("  目录结构 OK")

    props = parse_properties(out / "gradle.properties")
    ctx.props = props
    if props.get("unity.abiFilters") != ABI:
        die("selfcheck", "unity.abiFilters = %s，期望 %s" % (props.get("unity.abiFilters"), ABI))
    if props.get("unity.debugSymbolLevel") != "none":
        die("selfcheck", "unity.debugSymbolLevel = %s，期望 none" % props.get("unity.debugSymbolLevel"))
    target_sdk = int(props.get("unity.targetSdkVersion", "0"))
    if target_sdk not in TARGET_SDK_ALLOWED:
        die("selfcheck", "unity.targetSdkVersion = %d，不在 %s" % (target_sdk, TARGET_SDK_ALLOWED))
    for key in ("unity.androidSdkPath", "unity.androidNdkPath", "unity.jdkPath"):
        if not Path(props.get(key, "")).exists():
            die("selfcheck", "%s 指向的路径不存在：%s" % (key, props.get(key)))
    if props.get("unity.androidNdkVersion") != NDK_VERSION:
        die("selfcheck", "NDK 版本 %s 与矩阵 %s 不一致" % (props.get("unity.androidNdkVersion"), NDK_VERSION))
    log("  gradle.properties OK：abi=%s targetSdk=%d minSdk=%s template=%s" %
        (props["unity.abiFilters"], target_sdk, props.get("unity.minSdkVersion"), props.get("unityTemplateVersion")))

    # 2.2b 模块 DSL 字面值核对
    for mod in ("launcher", "unityLibrary"):
        text = read(out / mod / "build.gradle")
        pairs = [
            ("targetSdk", r"targetSdk\s+(\d+)", props.get("unity.targetSdkVersion")),
            ("minSdk", r"minSdk\s+(\d+)", props.get("unity.minSdkVersion")),
            ("compileSdk", r"compileSdk\s+(\d+)", props.get("unity.compileSdkVersion")),
        ]
        for label, pat, expect in pairs:
            m = re.search(pat, text)
            got = m.group(1) if m else None
            if got != expect:
                die("selfcheck", "%s/build.gradle 的 %s = %s，与 gradle.properties 的 %s 不一致" % (mod, label, got, expect))
        m = re.search(r'abiFilters\s+([^\n]+)', text)
        if not m or ABI not in m.group(1):
            die("selfcheck", "%s/build.gradle 的 abiFilters 不含 %s" % (mod, ABI))
        m = re.search(r'debugSymbolLevel\s+([^\n]+)', text)
        if not m or "none" not in m.group(1):
            die("selfcheck", "%s/build.gradle 的 debugSymbolLevel 不是 none" % mod)
        m = re.search(r'ndkVersion\s+"([^"]+)"', text)
        if not m or m.group(1) != props.get("unity.androidNdkVersion"):
            die("selfcheck", "%s/build.gradle 的 ndkVersion 与 props 不一致" % mod)
    log("  模块 DSL 字面值一致")

    # 2.3 fingerprint
    fp_file = out / "unityLibrary/src/main/resources/META-INF/com.android.games.engine.build_fingerprint"
    if not fp_file.is_file():
        die("selfcheck", "缺 build_fingerprint")
    fields = read(fp_file).strip().split(";")
    if not fields[0].startswith("6000.") or fields[1] != "IL2CPP":
        die("selfcheck", "build_fingerprint 异常：%s" % read(fp_file).strip())
    ctx.data("selfcheck")["build_fingerprint"] = read(fp_file).strip()
    log("  build_fingerprint：%s" % read(fp_file).strip())

    # 2.4 模块
    sg = read(out / "settings.gradle")
    for mod in (":launcher", ":unityLibrary"):
        if mod not in sg:
            die("selfcheck", "settings.gradle 缺少 %s" % mod)
    extra = re.findall(r"include\s+'([^']+)'", sg)
    extra = [e for e in extra if e not in (":launcher", ":unityLibrary")]
    for mod in extra:
        path = out / mod.replace(":", "/") / "build.gradle"
        if not path.is_file():
            die("selfcheck", "额外模块缺 build.gradle：%s" % mod)
        text = read(path)
        if "com.android.application" in text:
            die("selfcheck", "额外模块使用了 com.android.application：%s" % mod)
        if re.search(r"type:\s*Exec|System\.getenv|mavenLocal\(", text):
            die("selfcheck", "额外模块含可疑写法：%s" % mod)
    ctx.data("selfcheck")["extra_modules"] = extra
    log("  额外模块：%s" % (extra or "无"))

    # CMake 链路
    cpp = out / "unityLibrary/src/main/cpp/CMakeLists.txt"
    has_cmake = cpp.is_file()
    has_ext = "externalNativeBuild" in read(out / "unityLibrary/build.gradle")
    if has_cmake != has_ext:
        die("selfcheck", "CMake 链路不一致（cpp/CMakeLists.txt=%s, externalNativeBuild=%s）" % (has_cmake, has_ext))
    ctx.data("selfcheck")["cmake_link"] = has_cmake
    log("  CMake 链路：%s" % ("有" if has_cmake else "无"))

    # 2.5 非标准配置扫描
    hits = []
    for g in out.rglob("*.gradle"):
        text = read(g)
        for lineno, line in enumerate(text.splitlines(), 1):
            s = line.strip()
            if s.startswith("//"):
                continue
            for pat, label in (
                (r"mavenLocal\(", "mavenLocal"),
                (r"System\.getenv", "System.getenv"),
                (r"type:\s*Exec|tasks\.register\([^)]*,\s*Exec\)|project\.exec\s*\{", "Exec task"),
                (r"^\s*api\s+['\"]", "api 依赖"),
                (r"^\s*compileOnly\s+['\"]", "compileOnly 依赖"),
            ):
                if re.search(pat, s):
                    hits.append("%s:%d %s -> %s" % (g.relative_to(out).as_posix(), lineno, label, s))
    ctx.data("selfcheck")["nonstandard"] = hits
    for h in hits:
        log("  ⚠ 非标准配置：%s" % h)
    if not hits:
        log("  非标准配置扫描：零命中")

    # 2.6 仓库来源
    allowed = ("google()", "mavenCentral()", "gradlePluginPortal()", "flatDir")
    for g in out.rglob("*.gradle"):
        for lineno, line in enumerate(read(g).splitlines(), 1):
            if "repositories" in line or "mavenCentral" in line or "google()" in line:
                continue
            if re.search(r"maven\s*\{|url\s+['\"]http", line) and not any(a in line for a in allowed):
                die("selfcheck", "可疑依赖仓库：%s:%d %s" % (g.relative_to(out).as_posix(), lineno, line.strip()))
    log("  依赖仓库只含 google / mavenCentral / gradlePluginPortal / flatDir")

    # 2.7 工具链
    sdk, ndk, jdk = ctx.sdk_dir(), ctx.ndk_dir(), ctx.jdk_dir()
    compile_sdk = props.get("unity.compileSdkVersion")
    build_tools = props.get("unity.buildToolsVersion")
    if not (sdk / "platforms" / ("android-%s" % compile_sdk)).is_dir():
        die("selfcheck", "缺 SDK platform android-%s" % compile_sdk)
    if not (sdk / "build-tools" / build_tools).is_dir():
        die("selfcheck", "缺 build-tools %s" % build_tools)
    ndk_props = read(ndk / "source.properties")
    revision = re.search(r"Pkg\.Revision\s*=\s*(\S+)", ndk_props).group(1)
    release = re.search(r"Pkg\.ReleaseName\s*=\s*(\S+)", ndk_props).group(1)
    if revision != NDK_VERSION or revision != props.get("unity.androidNdkVersion"):
        die("selfcheck", "NDK Pkg.Revision = %s，与矩阵/工程声明不一致" % revision)
    ctx.data("selfcheck")["ndk_release"] = release
    if has_cmake and not (sdk / "cmake" / CMAKE_VERSION / "bin" / "cmake.exe").is_file():
        die("selfcheck", "有 CMake 链路但缺 cmake %s" % CMAKE_VERSION)
    rc, jout = run([jdk / "bin" / "java.exe", "-version"])
    major = re.search(r'version "(\d+)', jout)
    if not major or int(major.group(1)) != JDK_MAJOR:
        die("selfcheck", "JDK 主版本不是 %d：%s" % (JDK_MAJOR, jout.strip()[:120]))
    log("  工具链 OK：NDK %s（%s），build-tools %s，JDK %d，CMake %s" %
        (revision, release, build_tools, JDK_MAJOR, "有" if has_cmake else "不适用"))

    # 2.8 Gradle
    wrapper = read(out / "gradle/wrapper/gradle-wrapper.properties")
    m = re.search(r"distributionUrl=.*gradle-([0-9.]+)-(bin|all)\.zip", wrapper)
    if not m:
        die("selfcheck", "无法从 gradle-wrapper.properties 解析 Gradle 版本")
    want = m.group(1)
    jar, got = gradle_launcher(ctx)
    if jar and got == want:
        rc, outv = run([ctx.jdk_dir() / "bin" / "java.exe", "-cp", jar,
                        "org.gradle.launcher.GradleMain", "--version"])
        m2 = re.search(r"^Gradle\s+(\S+)", outv, re.M)
        if m2 and m2.group(1) == want:
            ctx.data("selfcheck")["gradle_version"] = want
            log("  Gradle：Unity 自带 %s（与 wrapper 一致）" % want)
            return
    die("selfcheck", "Unity 自带 Gradle 版本（%s）与 wrapper（%s）不一致，需下载官方分发包" % (got, want))


def step_staging(ctx):
    log("[staging] 建立 staging 副本")
    # 互斥锁
    lock = ctx.lock_dir
    if lock.exists():
        owner = (lock / "owner")
        info = read(owner) if owner.is_file() else ""
        pid = re.search(r"pid:\s*(\S+)", info)
        if pid and pid.group(1) != "null":
            try:
                os.kill(int(pid.group(1)), 0)
                die("staging", "另一实例正在处理（锁内 PID %s 存活）" % pid.group(1))
            except OSError:
                log("  陈旧锁（PID %s 已不存在），接管" % pid.group(1))
                rmtree(lock)
        else:
            die("staging", "锁存在但 PID 为 null，无法判断，请人工确认后删除：%s" % lock)
    try:
        lock.mkdir()
    except FileExistsError:
        die("staging", "无法获取锁：%s" % lock)
    (lock / "owner").write_text(
        "owner: vibelab_export.py\npid: null\nstarted_at: %s\n" %
        datetime.datetime.now().astimezone().isoformat(), encoding="utf-8")
    ctx.data("staging")["lock_acquired"] = True
    ctx.save()

    # journal 恢复
    journals = sorted(ctx.out.parent.glob(".vibelab-swap-*.json"))
    for jpath in journals:
        j = json.loads(read(jpath))
        if Path(j.get("original_path", "")) != ctx.out:
            continue
        phase = j.get("phase")
        log("  发现交换 journal（phase=%s），先恢复" % phase)
        if phase == "prepared":
            rmtree(ctx.staging)
            jpath.unlink()
        elif phase == "original_moved":
            if ctx.old.exists() and not ctx.out.exists():
                os.replace(ctx.old, ctx.out)
                rmtree(ctx.staging)
                jpath.unlink()
            else:
                die("staging", "journal 状态与磁盘不符（original_moved）")
        elif phase == "staging_promoted":
            rmtree(ctx.old)
            jpath.unlink()
        else:
            die("staging", "未知 journal phase：%s" % phase)

    if ctx.old.exists():
        die("staging", "存在 %s 且无 journal 指向，按硬性规则 10 停止" % ctx.old)

    if ctx.staging.exists():
        log("  staging 已存在且无 journal，删除重跑")
        rmtree(ctx.staging)

    fp = fingerprint(ctx.out)
    ctx.data("staging")["fingerprint"] = {k: list(v) for k, v in fp.items()}
    write_fingerprint_file(fp, ctx.fingerprint_file)
    ctx.save()
    log("  原工程指纹：%d 个文件 -> %s" % (len(fp), ctx.fingerprint_file))

    shutil.copytree(ctx.out, ctx.staging)
    if ctx.staging.stat().st_dev != ctx.out.stat().st_dev:
        die("staging", "副本与原工程不在同一设备")
    log("  staging：%s" % ctx.staging)


def step_prebuild(ctx):
    log("[prebuild] IL2CPP 预编译")
    st = ctx.staging
    for rel in ("unityLibrary/src/main/jniLibs/%s/libil2cpp.so" % ABI,
                "unityLibrary/symbols", "launcher/build/outputs/apk"):
        p = st / rel
        if p.is_dir():
            rmtree(p)
        elif p.exists():
            p.unlink()

    logf = ctx.log_path("gradle-buildIl2Cpp")
    rc, out = gradle(ctx, [":unityLibrary:buildIl2Cpp", "--rerun"], st, logf)
    if rc != 0:
        die("prebuild", "buildIl2Cpp 失败（退出码 %d）" % rc, out[-4000:])
    if re.search(r"> Task :unityLibrary:buildIl2Cpp (SKIPPED|UP-TO-DATE|FROM-CACHE)", out):
        die("prebuild", "buildIl2Cpp 未被真正执行（SKIPPED/UP-TO-DATE/FROM-CACHE）", out[-2000:])
    if "BUILD SUCCESSFUL" not in out:
        die("prebuild", "buildIl2Cpp 未报告 BUILD SUCCESSFUL", out[-2000:])

    so = st / "unityLibrary/src/main/jniLibs" / ABI / "libil2cpp.so"
    if not so.is_file():
        die("prebuild", "预编译后没有 libil2cpp.so")
    digest = sha256_file(so)
    ctx.data("prebuild")["il2cpp_sha256"] = digest
    ctx.data("prebuild")["il2cpp_size"] = so.stat().st_size
    ctx.save()
    log("  libil2cpp.so：%d 字节，sha256=%s" % (so.stat().st_size, digest))

    logf = ctx.log_path("gradle-assemble1")
    rc, out = gradle(ctx, [":launcher:assembleRelease"], st, logf)
    if rc != 0 or "BUILD SUCCESSFUL" not in out:
        hint = ""
        if "resource" in out and "not found" in out:
            hint = "（AAPT 资源链接失败：确认执行的是 :launcher:assembleRelease 而不是根目录 assembleRelease）"
        die("prebuild", "assembleRelease 失败%s" % hint, out[-4000:])
    if sha256_file(so) != digest:
        die("prebuild", "assembleRelease 后 libil2cpp.so 哈希变化")
    log("  assembleRelease 成功，libil2cpp.so 哈希未变")


def collect_apk_natives(ctx, apk_path):
    info = {}
    with zipfile.ZipFile(apk_path) as zf:
        for name in zf.namelist():
            if name.startswith("lib/%s/" % ABI) and name.endswith(RUNTIME_EXT):
                info[Path(name).name] = hashlib.sha256(zf.read(name)).hexdigest()
    return info


def step_verify(ctx):
    log("[verify] 删除前的完整验证")
    st = ctx.staging
    so = st / "unityLibrary/src/main/jniLibs" / ABI / "libil2cpp.so"

    hdr = elf_header(ctx, so)
    if hdr.get("Class") != "ELF64" or hdr.get("Machine") != "AArch64":
        die("verify", "libil2cpp.so 不是 ELF64/AArch64：%s" % hdr)

    ident = note_android_ident(ctx, so)
    if not ident:
        die("verify", "libil2cpp.so 缺 .note.android.ident")
    api, release, build = ident
    ndk_version = ctx.props["unity.androidNdkVersion"]
    ndk_release = ctx.data("selfcheck")["ndk_release"]
    if release != ndk_release or ndk_version.split(".")[-1] != build:
        die("verify", "NDK 双字段不符：so=%s/%s，工具链=%s/%s" %
            (release, build, ndk_release, ndk_version))
    log("  NDK 双字段：%s + %s（API %d）" % (release, build, api))

    apk = st / "launcher/build/outputs/apk/release/launcher-release.apk"
    if not apk.is_file():
        die("verify", "没有产出 APK")

    # 全部 so：解包后逐个检查
    apk_dir = ctx.work / "apk1"
    if apk_dir.exists():
        rmtree(apk_dir)
    with zipfile.ZipFile(apk) as zf:
        zf.extractall(apk_dir)
    libs = sorted((apk_dir / "lib" / ABI).glob("*.so"))
    if not libs:
        die("verify", "APK 内没有 native 库")
    low_align, inventory = [], {}
    for lib in libs:
        hdr = elf_header(ctx, lib)
        if hdr.get("Class") != "ELF64" or hdr.get("Machine") != "AArch64":
            die("verify", "APK 内 %s 不是 ELF64/AArch64" % lib.name)
        aligns = load_alignments(ctx, lib)
        worst = min(int(a, 16) for a in aligns) if aligns else 0
        if worst < 0x4000:
            low_align.append((lib.name, aligns[0]))
        inventory[lib.name] = sha256_file(lib)
    log("  APK 内 %d 个 native 库全部为 ELF64/AArch64" % len(libs))

    unity_self = {"libil2cpp.so", "libmain.so", "libunity.so"}
    missing = unity_self - set(inventory)
    if missing:
        die("verify", "APK 内缺 Unity 自产库：%s" % ", ".join(sorted(missing)))

    if low_align:
        msg = "16 KB 兼容性警告（LOAD 对齐 < 0x4000）：" + ", ".join("%s=%s" % kv for kv in low_align)
        if ctx.policy == "enforce":
            die("verify", msg)
        log("  ⚠ " + msg)
    log("  页对齐：%d/%d 个 so ≥ 0x4000" % (len(libs) - len(low_align), len(libs)))

    # zipalign
    zipalign = ctx.sdk_dir() / "build-tools" / ctx.props["unity.buildToolsVersion"] / "zipalign.exe"
    rc, zout = run([zipalign, "-c", "-P", "16", "-v", "4", str(apk)])
    if rc != 0:
        die("verify", "zipalign 校验失败（ZIP 结构或 4 字节对齐损坏）", zout[-2000:])
    compressed = len(re.findall(r"\.so \(OK - compressed\)", zout))
    log("  zipalign：通过；%d 个 so 为压缩存放（useLegacyPackaging），不提供 16 KB 信息" % compressed)

    ctx.data("verify")["inventory"] = inventory
    ctx.data("verify")["low_align"] = low_align
    ctx.data("verify")["native_count"] = len(libs)
    ctx.data("verify")["apk_size"] = apk.stat().st_size
    ctx.save()
    log("  验证全部通过（%d 个 so，APK %d 字节）" % (len(libs), apk.stat().st_size))


def step_slim(ctx):
    log("[slim] 瘦身：删 Il2CppOutputProject，禁用 buildIl2Cpp")
    st = ctx.staging
    proj = st / "unityLibrary/src/main/Il2CppOutputProject"
    if not proj.is_dir():
        die("slim", "找不到 Il2CppOutputProject")
    size = sum(f.stat().st_size for f in proj.rglob("*") if f.is_file())
    rmtree(proj)
    log("  删除 Il2CppOutputProject（%.0f MB）" % (size / 1024 ** 2))

    gradle_file = st / "unityLibrary/build.gradle"
    original = read(gradle_file)
    (ctx.work / "build.gradle.pre-slim").write_text(original, encoding="utf-8")

    line = 'jni.srcDirs = ["src/main/Il2CppOutputProject"]'
    if original.count(line) != 1:
        die("slim", "jni.srcDirs 目标行出现 %d 次，需人工处理" % original.count(line))
    text = original.replace(line, "jni.srcDirs = []")

    # 末尾追加禁用语句（不改原任务体）
    nl = "\r\n" if "\r\n" in original else "\n"
    if not text.endswith(nl):
        text += nl
    text += nl + "tasks.named('buildIl2Cpp').configure { enabled = false }" + nl
    gradle_file.write_bytes(text.encode("utf-8"))

    # 断言：只允许四类差异
    before_lines = original.splitlines()
    after_lines = text.splitlines()
    allowed_extra = 3
    if len(after_lines) - len(before_lines) > allowed_extra:
        die("slim", "build.gradle 差异超出允许范围")
    changed = [(i, a, b) for i, (a, b) in enumerate(zip(before_lines, after_lines)) if a != b]
    for i, a, b in changed:
        if "jni.srcDirs" not in a:
            die("slim", "build.gradle 第 %d 行出现非预期改动：%s -> %s" % (i + 1, a, b))
    if text.count("enabled = false") != 1:
        die("slim", "禁用语句出现 %d 次" % text.count("enabled = false"))

    rc, out = gradle(ctx, ["tasks"], st, ctx.log_path("gradle-tasks"))
    if rc != 0 or "BUILD SUCCESSFUL" not in out:
        die("slim", "改动后 gradle tasks 无法解析", out[-3000:])
    log("  瘦身完成，gradle tasks 可正常解析")


def step_cleanup(ctx):
    log("[cleanup] 清理中间产物")
    st = ctx.staging
    targets = ["local.properties", "unityLibrary/symbols"]
    for t in targets:
        p = st / t
        if p.is_dir():
            rmtree(p)
            log("  删除 %s/" % t)
        elif p.exists():
            p.unlink()
            log("  删除 %s" % t)

    for base in (".", "launcher", "unityLibrary", "unityLibrary/xrmanifest.androidlib"):
        for name in ("build", ".gradle", ".cxx"):
            p = st / base / name
            if p.is_dir():
                rmtree(p)
                log("  删除 %s/%s/" % (base, name))
    for p in list(st.glob("*_BurstDebugInformation_DoNotShip")):
        rmtree(p)
        log("  删除 %s" % p.name)

    gitignore = st / ".gitignore"
    entries = [
        "/local.properties", "/unityLibrary/symbols/", "/build/", "/.gradle/", "/.cxx/",
        "/launcher/build/", "/launcher/.gradle/", "/launcher/.cxx/",
        "/unityLibrary/build/", "/unityLibrary/.gradle/", "/unityLibrary/.cxx/",
        "/unityLibrary/xrmanifest.androidlib/build/",
        "/unityLibrary/xrmanifest.androidlib/.gradle/",
        "/unityLibrary/xrmanifest.androidlib/.cxx/",
        "/*_BurstDebugInformation_DoNotShip/", "*.apk",
    ]
    existing = read(gitignore).splitlines() if gitignore.is_file() else []
    merged = list(existing)
    for e in entries:
        if e not in merged:
            merged.append(e)
    gitignore.write_text("\n".join(merged) + "\n", encoding="utf-8")
    log("  .gitignore：%d 条" % len(merged))

    props_path = st / "gradle.properties"
    lines = []
    for line in read(props_path).splitlines(keepends=True):
        if line.startswith("unityProjectPath=") or line.startswith("unity.projectPath="):
            lines.append(line.split("=", 1)[0] + "=" + ("\r\n" if line.endswith("\r\n") else "\n"))
        else:
            lines.append(line)
    props_path.write_bytes("".join(lines).encode("utf-8"))
    log("  已清空 unityProjectPath / unity.projectPath 的值")


def step_finalbuild(ctx):
    log("[finalbuild] 本机终验")
    st = ctx.staging
    for base in (".", "launcher", "unityLibrary", "unityLibrary/xrmanifest.androidlib"):
        for name in ("build", ".gradle", ".cxx"):
            p = st / base / name
            if p.is_dir():
                rmtree(p)

    rc, out = gradle(ctx, [":launcher:assembleRelease"], st, ctx.log_path("gradle-assemble2"))
    if rc != 0 or "BUILD SUCCESSFUL" not in out:
        die("finalbuild", "终验 assembleRelease 失败", out[-4000:])
    if "buildIl2Cpp SKIPPED" not in out:
        die("finalbuild", "终验中 buildIl2Cpp 未出现 SKIPPED", out[-3000:])
    log("  构建成功，buildIl2Cpp SKIPPED")

    apk = st / "launcher/build/outputs/apk/release/launcher-release.apk"
    if not apk.is_file():
        die("finalbuild", "终验没有产出 APK")
    inventory = collect_apk_natives(ctx, apk)
    prev = ctx.data("verify")["inventory"]
    if inventory != prev:
        only_now = set(inventory) - set(prev)
        only_before = set(prev) - set(inventory)
        changed = [k for k in set(prev) & set(inventory) if prev[k] != inventory[k]]
        die("finalbuild", "APK 内 native 库与第五步不一致",
            "新增 %s；消失 %s；哈希变化 %s" % (sorted(only_now), sorted(only_before), sorted(changed)))
    baseline = ctx.data("prebuild")["il2cpp_sha256"]
    if inventory.get("libil2cpp.so") != baseline:
        die("finalbuild", "APK 内 libil2cpp.so 与预编译基准不一致")
    log("  APK 内 %d 个 native 库与第五步逐项一致，libil2cpp.so 与基准一致" % len(inventory))

    # 对齐 + zipalign 复检
    apk_dir = ctx.work / "apk2"
    if apk_dir.exists():
        rmtree(apk_dir)
    with zipfile.ZipFile(apk) as zf:
        zf.extractall(apk_dir)
    low = []
    for lib in sorted((apk_dir / "lib" / ABI).glob("*.so")):
        aligns = load_alignments(ctx, lib)
        worst = min(int(a, 16) for a in aligns) if aligns else 0
        if worst < 0x4000:
            low.append((lib.name, aligns[0]))
    ctx.data("finalbuild")["low_align"] = low
    if low and ctx.policy == "enforce":
        die("finalbuild", "16 KB 对齐硬校验失败：%s" % low)
    zipalign = ctx.sdk_dir() / "build-tools" / ctx.props["unity.buildToolsVersion"] / "zipalign.exe"
    rc, zout = run([zipalign, "-c", "-P", "16", "-v", "4", str(apk)])
    if rc != 0:
        die("finalbuild", "终验 zipalign 失败", zout[-2000:])
    log("  对齐复检：%d/%d ≥ 0x4000（策略 %s）；zipalign 通过" %
        (len(inventory) - len(low), len(inventory), ctx.policy))

    # 终验后再次删除构建目录
    for base in (".", "launcher", "unityLibrary", "unityLibrary/xrmanifest.androidlib"):
        for name in ("build", ".gradle", ".cxx"):
            p = st / base / name
            if p.is_dir():
                rmtree(p)
    ctx.save()
    log("  已清理构建目录，工程内不留 APK")


def step_manifest(ctx):
    log("[manifest] 写入 .vibelab-prebuilt.json")
    st = ctx.staging
    jni = st / "unityLibrary/src/main/jniLibs" / ABI
    items = [{"name": p.name, "sha256": sha256_file(p)}
             for p in sorted(jni.glob("*.so"), key=lambda p: p.name.encode("utf-8"))]
    meta = st / "unityLibrary/src/main/assets/bin/Data/Managed/Metadata/global-metadata.dat"
    if not meta.is_file():
        die("manifest", "找不到 global-metadata.dat")
    manifest = {
        "schema": 1,
        "processor_revision": "il2cpp-prebuild-v6",
        "il2cpp_so_sha256": ctx.data("prebuild")["il2cpp_sha256"],
        "global_metadata_sha256": sha256_file(meta),
        "unity_version": ctx.data("selfcheck")["build_fingerprint"].split(";")[0],
        "unity_template_version": ctx.props["unityTemplateVersion"],
        "ndk_version": ctx.props["unity.androidNdkVersion"],
        "abi": [ABI],
        "target_sdk": int(ctx.props["unity.targetSdkVersion"]),
        "native_inventory": items,
        "generated_at": datetime.datetime.now(datetime.timezone.utc)
                        .strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z",
    }
    tmp = st / ".vibelab-prebuilt.json.tmp"
    tmp.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    os.replace(tmp, st / ".vibelab-prebuilt.json")
    ctx.data("manifest")["content"] = manifest
    ctx.save()
    log("  写入完成：%d 个 native 库入库" % len(items))


def step_swap(ctx):
    log("[swap] 交换 staging 为正式目录")
    fp = fingerprint(ctx.out)
    before = {k: tuple(v) for k, v in ctx.data("staging")["fingerprint"].items()}
    changes = diff_fingerprint(before, fp)
    if changes:
        for c in changes:
            log("  差异：%s" % c)
        die("swap", "原工程在流程期间被修改（%d 处），不交换，两边都保留" % len(changes))
    log("  原工程指纹与第三步一致")

    swap_uuid = str(uuid.uuid4())
    journal = ctx.out.parent / (".vibelab-swap-%s.json" % swap_uuid)
    j = {
        "uuid": swap_uuid,
        "original_path": str(ctx.out),
        "staging_path": str(ctx.staging),
        "old_path": str(ctx.old),
        "phase": "prepared",
        "updated_at": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    }

    def write_journal():
        tmp = journal.with_suffix(".tmp")
        tmp.write_text(json.dumps(j, indent=2) + "\n", encoding="utf-8")
        os.replace(tmp, journal)

    write_journal()
    os.replace(ctx.out, ctx.old)
    j["phase"] = "original_moved"
    j["updated_at"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    write_journal()
    os.replace(ctx.staging, ctx.out)
    j["phase"] = "staging_promoted"
    j["updated_at"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    write_journal()

    rmtree(ctx.old)
    journal.unlink()
    if ctx.fingerprint_file.exists():
        ctx.fingerprint_file.unlink()
    release_lock(ctx)
    log("  交换完成：%s" % ctx.out)


def release_lock(ctx):
    """只释放本次运行自己创建的锁。"""
    if not ctx.state.get("staging", {}).get("lock_acquired"):
        return
    try:
        if not ctx.lock_dir.exists():
            return
        owner = ctx.lock_dir / "owner"
        if owner.is_file():
            owner.unlink()
        ctx.lock_dir.rmdir()
        ctx.state["staging"]["lock_acquired"] = False
        ctx.save()
        log("  已释放锁")
    except Exception as exc:
        log("  [警告] 释放锁失败：%s" % exc)


STEP_FUNC = {
    "check": step_check,
    "baseline": step_baseline,
    "export": step_export,
    "selfcheck": step_selfcheck,
    "staging": step_staging,
    "prebuild": step_prebuild,
    "verify": step_verify,
    "slim": step_slim,
    "cleanup": step_cleanup,
    "finalbuild": step_finalbuild,
    "manifest": step_manifest,
    "swap": step_swap,
}


# ---------------------------------------------------------------- 报告
def print_report(ctx):
    d = ctx.state
    bf = d.get("selfcheck", {}).get("build_fingerprint", "")
    version = bf.split(";")[0] if bf else d.get("check", {}).get("unity_version", "")
    template = bf.split(";")[1] if ";" in bf else ""
    inv = d.get("verify", {}).get("inventory", {})
    low = d.get("finalbuild", {}).get("low_align") or d.get("verify", {}).get("low_align") or []
    so_size = d.get("prebuild", {}).get("il2cpp_size", 0)
    extras = d.get("selfcheck", {}).get("extra_modules", [])
    cmake = d.get("selfcheck", {}).get("cmake_link", False)

    def human(n):
        return "%.0f MB" % (n / 1024 ** 2) if n else "未测量"

    log("")
    log("✅ Unity 导出 + IL2CPP 预编译完成")
    log("")
    log("Unity          %s（导出模板 %s）" % (version, ctx.props.get("unityTemplateVersion", "?")))
    log("Backend / ABI  IL2CPP / %s；compile %s / target %s / min %s" % (
        ABI, ctx.props.get("unity.compileSdkVersion"), ctx.props.get("unity.targetSdkVersion"),
        ctx.props.get("unity.minSdkVersion")))
    log("libil2cpp.so   %s（%d 字节），NDK %s" % (human(so_size), so_size,
                                                d.get("selfcheck", {}).get("ndk_release", "?")))
    log("本机终验       构建成功，buildIl2Cpp SKIPPED")
    log("               APK 内 so 校验一致；页对齐 %d/%d 个 so ≥ 0x4000（策略 %s）" % (
        len(inv) - len(low), len(inv), ctx.policy))
    log("CMake 链路     %s" % ("有" if cmake else "无"))
    log("额外模块       %s" % (", ".join(extras) if extras else "无"))
    log("偏离           %s" % (", ".join(d.get("export", {}).get("unity_rewrites", [])) or "无"))
    warn = [w for w in d.get("check", {}).get("warnings", [])]
    if low:
        warn.append("16 KB 兼容性警告：%d 个 so LOAD 对齐低于 0x4000（%s）" %
                    (len(low), ", ".join(n for n, _ in low)))
    for h in d.get("selfcheck", {}).get("nonstandard", []):
        warn.append("非标准配置：" + h)
    log("警告           %s" % ("；".join(warn) if warn else "无"))
    log("")
    log("工程：%s" % ctx.out)


# ---------------------------------------------------------------- 入口
def main():
    ap = argparse.ArgumentParser(description="VibeLab Unity -> Android Gradle 导出流水线")
    ap.add_argument("--project", required=True, help="Unity 工程根目录")
    ap.add_argument("--out", required=True, help="导出目录（必须为空或不存在）")
    ap.add_argument("--work", default=None, help="工作目录（日志/状态/基线副本），默认 <out 父目录>/_vibelab")
    ap.add_argument("--all", action="store_true", help="跑完整流程")
    ap.add_argument("--from", dest="from_step", choices=STEPS, help="从该步开始跑到结尾")
    ap.add_argument("--only", dest="only_step", choices=STEPS, help="只跑该步")
    ap.add_argument("--policy", default=DEFAULT_PAGE_SIZE_POLICY, choices=["warn", "enforce"])
    args = ap.parse_args()

    project = Path(args.project)
    out = Path(args.out)
    work = Path(args.work) if args.work else out.parent / "_vibelab"
    ctx = Ctx(project, out, work, args.policy)
    work.mkdir(parents=True, exist_ok=True)

    if args.only_step:
        steps = [args.only_step]
    elif args.from_step:
        steps = STEPS[STEPS.index(args.from_step):]
    elif args.all:
        steps = STEPS
    else:
        ap.error("需要 --all / --from / --only 之一")

    started = datetime.datetime.now()
    log("=" * 72)
    log("VibeLab 导出流水线：%s" % " -> ".join(steps))
    log("工程：%s" % ctx.project)
    log("导出：%s" % ctx.out)
    log("=" * 72)

    try:
        for name in steps:
            STEP_FUNC[name](ctx)
            ctx.data(name)["done_at"] = datetime.datetime.now().astimezone().isoformat()
            ctx.save()
    except SystemExit:
        release_lock(ctx)
        raise
    except Exception as exc:  # noqa: BLE001
        release_lock(ctx)
        die("pipeline", "未预期异常：%s" % exc)

    elapsed = (datetime.datetime.now() - started).total_seconds() / 60
    if STEPS[-1] in steps:
        print_report(ctx)
    log("耗时 %.1f 分钟" % elapsed)


if __name__ == "__main__":
    main()
