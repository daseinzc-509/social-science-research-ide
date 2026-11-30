"""独立托管 CPU-only Docling 本地解析引擎的生命周期管理。

设计目标：
1. 源码开发与完整打包（full）模式下，若当前 Python 环境已安装 Docling，直接零开销运行；
2. 瘦壳打包（slim）模式下，主程序不含 torch / docling / transformers / scipy / cv2，
   研究者在「设置 → 模型配置中心 → Docling / 增强」点击一次即可在
   `user_root()/engine/docling/venv` 中按需安装独立 CPU-only Docling 运行时；
3. 安装与验证子进程严格复用 `network_settings.download_environment()`（继承用户下载代理，
   剥离全部 AI API Key / Token），并在独立离线子进程中完成真实导入与 PyTorch CPU 自检后，
   才原子写入状态清单。
"""

from __future__ import annotations

import functools
import importlib.metadata
import importlib.util
import json
import os
import queue
import shutil
import subprocess
import sys
import threading
import time
from collections.abc import Callable
from datetime import datetime, timezone
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from .network_settings import download_environment
from .user_storage import _atomic_bytes, user_config_dir, user_engine_dir, user_root

PINNED_DOCLING_VERSION = "2.134.0"
# docling 2.134.0 强依赖 rapidocr.utils.model_resolver.PP_OCRV6_LANGS；
# rapidocr>=3.10.0 已移除该私有符号，因此必须精确锁定经过实测验证的版本。
PINNED_RAPIDOCR_VERSION = "3.9.2"
PYTORCH_CPU_INDEX_URL = "https://download.pytorch.org/whl/cpu"

# 支持官方源与国内常用镜像；PyTorch CPU 轮子始终优先指向官方 CPU index 避免拉取 CUDA 巨包
MIRROR_PRESETS: dict[str, dict[str, str]] = {
    "default": {
        "label": "官方源（PyPI + PyTorch CPU）",
        "pypi_index": "https://pypi.org/simple",
        "torch_index": PYTORCH_CPU_INDEX_URL,
    },
    "tsinghua": {
        "label": "清华大学 PyPI 镜像（推荐国内）",
        "pypi_index": "https://pypi.tuna.tsinghua.edu.cn/simple",
        "torch_index": PYTORCH_CPU_INDEX_URL,
    },
    "aliyun": {
        "label": "阿里云 PyPI 镜像（推荐国内）",
        "pypi_index": "https://mirrors.aliyun.com/pypi/simple/",
        "torch_index": PYTORCH_CPU_INDEX_URL,
    },
}

TORCH_CPU_PACKAGES: tuple[str, ...] = ("torch", "torchvision")
CORE_ENGINE_PACKAGES: tuple[str, ...] = (
    f"docling=={PINNED_DOCLING_VERSION}",
    f"rapidocr=={PINNED_RAPIDOCR_VERSION}",
    "onnxruntime>=1.17,<2",
    "pypdfium2",
    "pydantic>=2.7,<3",
)

_ENGINE_LOCK = threading.Lock()


def engine_directory() -> Path:
    return user_engine_dir() / "docling"


def engine_venv_dir() -> Path:
    return engine_directory() / "venv"


def engine_python_executable(venv_dir: Path | None = None) -> Path:
    base = venv_dir if venv_dir is not None else engine_venv_dir()
    if sys.platform == "win32":
        return base / "Scripts" / "python.exe"
    return base / "bin" / "python"


def engine_state_path() -> Path:
    return user_config_dir() / "docling-engine-state.json"


def worker_package_root() -> Path | None:
    """定位可供托管虚拟环境通过 PYTHONPATH 导入 sociology_research 的目录。"""
    if getattr(sys, "frozen", False):
        exe_dir = Path(sys.executable).resolve().parent
        meipass = getattr(sys, "_MEIPASS", None)
        candidates = []
        if meipass:
            candidates.append(Path(meipass) / "sra_src")
        candidates.extend([
            exe_dir / "_internal" / "sra_src",
            exe_dir / "sra_src",
        ])
        for candidate in candidates:
            if (candidate / "sociology_research" / "__init__.py").is_file():
                return candidate
        return None
    src_dir = Path(__file__).resolve().parents[1]
    if (src_dir / "sociology_research" / "__init__.py").is_file():
        return src_dir
    return None


def find_uv_executable() -> Path | None:
    """按优先级查找 uv 可执行文件：显式环境变量 → 应用随包目录 → 系统 PATH。"""
    explicit = os.environ.get("SRA_UV_PATH", "").strip()
    if explicit:
        candidate = Path(explicit).expanduser()
        if candidate.is_file():
            return candidate.resolve()

    binary = "uv.exe" if sys.platform == "win32" else "uv"
    exe_dir = Path(sys.executable).resolve().parent
    search_dirs = [exe_dir, exe_dir / "tools", exe_dir / "_internal", exe_dir / "_internal" / "tools"]
    meipass = getattr(sys, "_MEIPASS", None)
    if meipass:
        mp = Path(meipass)
        search_dirs.extend([mp, mp / "tools"])
    for folder in search_dirs:
        candidate = folder / binary
        if candidate.is_file():
            return candidate.resolve()

    discovered = shutil.which("uv")
    return Path(discovered).resolve() if discovered else None


def embedded_docling_version() -> str | None:
    """检测当前进程自身是否已内置安装 Docling。"""
    try:
        if importlib.util.find_spec("docling") is None:
            return None
    except (ModuleNotFoundError, ValueError):
        return None
    try:
        return importlib.metadata.version("docling")
    except importlib.metadata.PackageNotFoundError:
        return "installed"


def read_engine_state() -> dict[str, Any]:
    path = engine_state_path()
    if not path.is_file():
        return {}
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {}
    return data if isinstance(data, dict) else {}


def _write_engine_state(state: dict[str, Any]) -> None:
    payload = (json.dumps(state, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    _atomic_bytes(engine_state_path(), payload)


def managed_engine_ready() -> bool:
    """只有托管虚拟环境 Python 存在且通过独立离线自检后才视为就绪。"""
    state = read_engine_state()
    if state.get("verified") is not True:
        return False
    version = str(state.get("docling_version", "") or "").strip()
    if not version or version == "missing":
        return False
    expected_python = engine_python_executable()
    if not expected_python.is_file():
        return False
    recorded = str(state.get("python_executable", "") or "").strip()
    if recorded:
        try:
            if Path(recorded).resolve() != expected_python.resolve():
                return False
        except OSError:
            return False
    return True


def active_docling_version() -> str:
    """返回当前生效的 Docling 版本（内置优先，其次已验证的独立托管引擎）。"""
    embedded = embedded_docling_version()
    if embedded:
        return embedded
    if managed_engine_ready():
        return str(read_engine_state().get("docling_version", "missing"))
    return "missing"


def validate_mirror_preset(preset: str) -> str:
    key = str(preset or "default").strip().casefold() or "default"
    if key not in MIRROR_PRESETS:
        allowed = ", ".join(MIRROR_PRESETS)
        raise ValueError(f"Unsupported mirror_preset '{preset}'. Allowed: {allowed}")
    return key


def validate_custom_pypi_index(raw: str) -> str:
    url = str(raw or "").strip()
    if not url:
        return ""
    if any(ch.isspace() for ch in url):
        raise ValueError("Custom PyPI index URL must not contain whitespace.")
    parsed = urlsplit(url)
    host = (parsed.hostname or "").casefold()
    is_local = host in {"localhost", "127.0.0.1", "::1"}
    if parsed.username or parsed.password:
        raise ValueError("Custom PyPI index URL must not embed credentials.")
    if parsed.query or parsed.fragment:
        raise ValueError("Custom PyPI index URL must not include query parameters or fragments.")
    if parsed.scheme == "https":
        if not host:
            raise ValueError("Custom PyPI index URL requires a valid hostname.")
    elif parsed.scheme == "http" and is_local:
        pass
    else:
        raise ValueError("Custom PyPI index URL must use https:// (http:// is allowed only for localhost).")
    return url.rstrip("/")


def engine_status() -> dict[str, Any]:
    """返回本地 Docling 解析引擎的完整可读状态（零副作用，不创建目录）。"""
    embedded_ver = embedded_docling_version()
    managed_ok = managed_engine_ready()
    state = read_engine_state()
    uv_path = find_uv_executable()

    if embedded_ver:
        mode = "embedded"
        version = embedded_ver
    elif managed_ok:
        mode = "managed"
        version = str(state.get("docling_version", "missing"))
    else:
        mode = "missing"
        version = "missing"

    return {
        "mode": mode,
        "ready": bool(embedded_ver or managed_ok),
        "embedded_available": bool(embedded_ver),
        "managed_available": bool(managed_ok),
        "managed_python_exists": engine_python_executable().is_file(),
        "managed_dir_exists": engine_directory().exists(),
        "docling_version": version,
        "torch_version": str(state.get("torch_version", "")) if managed_ok else "",
        "pinned_docling_version": PINNED_DOCLING_VERSION,
        "engine_dir": str(engine_directory().resolve()),
        "python_executable": str(engine_python_executable().resolve()),
        "uv_available": uv_path is not None,
        "uv_path": str(uv_path) if uv_path is not None else "",
        "mirror_preset": str(state.get("mirror_preset", "default") or "default"),
        "custom_pypi_index": str(state.get("custom_pypi_index", "") or ""),
        "installed_at": str(state.get("installed_at", "")) if managed_ok else "",
        "verified_at": str(state.get("verified_at", "")) if managed_ok else "",
        "mirrors": [
            {"id": key, "label": item["label"]}
            for key, item in MIRROR_PRESETS.items()
        ],
    }


def _emit(progress: Callable[[str], None] | None, message: str) -> None:
    if progress is not None:
        progress(message)


def _step_progress(
    progress: Callable[[str], None] | None,
    step_index: int,
    total_steps: int,
) -> Callable[[str], None] | None:
    """为安装阶段的所有进度与心跳消息统一附加 `[i/N]` 前缀，同时保持 stage_label 兼容。"""
    if progress is None:
        return None
    prefix = f"[{step_index}/{total_steps}] "

    def emit(message: str) -> None:
        text = str(message or "").strip()
        if not text:
            return
        if text.startswith("[") and "/" in text[:6]:
            progress(text)
        else:
            progress(prefix + text)

    return emit


def _format_elapsed(seconds: float) -> str:
    total = max(0, int(seconds))
    minutes, secs = divmod(total, 60)
    return f"{minutes:02d}:{secs:02d}"


def _directory_bytes_fast(paths: tuple[Path, ...]) -> int:
    """轻量统计缓存/虚拟环境目录已写入总字节数（容忍并发临时文件，设遍历上限防卡顿）。"""
    total = 0
    visited = 0
    deadline = time.monotonic() + 0.35
    seen: set[Path] = set()
    for root in paths:
        try:
            resolved = root.resolve()
        except OSError:
            resolved = root
        if resolved in seen or not resolved.exists():
            continue
        seen.add(resolved)
        stack = [resolved]
        while stack and visited < 5000 and time.monotonic() < deadline:
            current = stack.pop()
            try:
                with os.scandir(current) as entries:
                    for entry in entries:
                        visited += 1
                        if visited >= 5000:
                            break
                        try:
                            if entry.is_dir(follow_symlinks=False):
                                stack.append(Path(entry.path))
                            elif entry.is_file(follow_symlinks=False):
                                total += entry.stat(follow_symlinks=False).st_size
                        except OSError:
                            continue
            except OSError:
                continue
    return total


def _is_safe_log_line(line: str) -> bool:
    """过滤可能包含凭据、签名令牌或原始下载链接的输出行。"""
    if not line or line.startswith("SRA_ENGINE_PROBE_JSON:"):
        return False
    return "http://" not in line and "https://" not in line and "@" not in line


def _safe_diagnostic_tail(lines: list[str], *, limit: int = 4) -> str:
    safe = [line.strip()[:160] for line in lines if _is_safe_log_line(line.strip())]
    if not safe:
        return ""
    return " 诊断摘要：" + " | ".join(safe[-limit:])


def _engine_install_env(*, offline: bool = False) -> dict[str, str]:
    """构造隔离的引擎安装/自检环境：继承下载代理、剥离 API Key、收敛缓存目录。"""
    env = download_environment(offline=offline)
    cache_root = user_root() / "cache"
    env.setdefault("UV_CACHE_DIR", str(cache_root / "uv"))
    env.setdefault("PIP_CACHE_DIR", str(cache_root / "pip"))
    env["PIP_DISABLE_PIP_VERSION_CHECK"] = "1"
    env["PYTHONUTF8"] = "1"
    # 防止开发机激活的外部 venv 干扰 uv/pip 目标环境识别
    env.pop("VIRTUAL_ENV", None)
    return env


def _default_command_runner(
    args: list[str],
    *,
    env: dict[str, str],
    progress: Callable[[str], None] | None,
    stage_label: str,
    watch_dirs: tuple[Path, ...] = (),
    heartbeat_seconds: float = 3.5,
) -> tuple[int, list[str]]:
    """无 shell 执行子进程，支持非阻塞进度转发、增量字节心跳与秒级取消终止。"""
    captured: list[str] = []
    interval = max(0.05, float(heartbeat_seconds))
    baseline_bytes = _directory_bytes_fast(watch_dirs) if watch_dirs else 0
    started = time.monotonic()
    last_emit = started

    with subprocess.Popen(
        args,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
    ) as child:
        assert child.stdout is not None
        line_queue: queue.Queue[str | None] = queue.Queue()

        def _pump_stdout() -> None:
            try:
                assert child.stdout is not None
                for raw_line in child.stdout:
                    line_queue.put(raw_line)
            except Exception:
                pass
            finally:
                line_queue.put(None)

        reader = threading.Thread(target=_pump_stdout, daemon=True)
        reader.start()

        try:
            eof = False
            while not eof:
                wait_slice = min(0.5, interval)
                try:
                    raw_line = line_queue.get(timeout=wait_slice)
                except queue.Empty:
                    now = time.monotonic()
                    if now - last_emit >= interval:
                        elapsed = _format_elapsed(now - started)
                        if watch_dirs:
                            current_bytes = _directory_bytes_fast(watch_dirs)
                            delta_mb = max(0, current_bytes - baseline_bytes) / (1024 * 1024)
                            if delta_mb >= 0.1:
                                _emit(
                                    progress,
                                    f"{stage_label}：进行中（已用时 {elapsed}，已写入 {delta_mb:.1f} MB）",
                                )
                            else:
                                _emit(
                                    progress,
                                    f"{stage_label}：进行中（已用时 {elapsed}，正在解析依赖或等待网络响应…）",
                                )
                        else:
                            _emit(progress, f"{stage_label}：进行中（已用时 {elapsed}）")
                        last_emit = time.monotonic()
                    continue

                if raw_line is None:
                    eof = True
                    continue

                line = raw_line.strip()
                if not line:
                    continue
                captured.append(line[:240])
                if len(captured) > 40:
                    captured.pop(0)
                if not _is_safe_log_line(line):
                    continue
                if any(
                    token in line
                    for token in (
                        "Resolved ",
                        "Prepared ",
                        "Installed ",
                        "Downloaded ",
                        "Creating virtual environment",
                        "Using CPython",
                        "Collecting ",
                        "Successfully installed",
                        "Audited ",
                        "Uninstalled ",
                        "Building ",
                        "Built ",
                    )
                ):
                    _emit(progress, f"{stage_label}: {line[:150]}")
                    last_emit = time.monotonic()
            code = child.wait()
        except BaseException:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=3)
            try:
                child.stdout.close()
            except OSError:
                pass
            raise
        finally:
            reader.join(timeout=1.0)
    return code, captured


_VERIFY_PROBE_SCRIPT = (
    "import importlib.metadata, json, pathlib, sys; "
    "import torch, pypdfium2, rapidocr, onnxruntime; "
    "from docling.document_converter import DocumentConverter; "
    "from docling.datamodel.pipeline_options import PdfPipelineOptions, RapidOcrOptions, OcrMode, TableFormerMode; "
    "from docling.utils.model_downloader import _parse_rapidocr_model_spec; "
    "manifest = pathlib.Path(rapidocr.__file__).resolve().parent / 'default_models.yaml'; "
    "assert manifest.is_file() and manifest.stat().st_size > 0, 'RapidOCR default_models.yaml missing'; "
    "spec = _parse_rapidocr_model_spec('onnxruntime:ch'); "
    "assert spec.backend == 'onnxruntime' and spec.user_lang, f'Invalid RapidOCR spec: {spec!r}'; "
    "opts = PdfPipelineOptions(); "
    "opts.ocr_options = RapidOcrOptions(backend='onnxruntime', lang=['ch'], mode=OcrMode.FULL_PAGE); "
    "assert int(torch.tensor([2, 3]).sum().item()) == 5, 'PyTorch CPU tensor check failed'; "
    "payload = {"
    "'docling_version': importlib.metadata.version('docling'), "
    "'rapidocr_version': importlib.metadata.version('rapidocr'), "
    "'torch_version': getattr(torch, '__version__', ''), "
    "'python_version': sys.version.split()[0]"
    "}; "
    "print('SRA_ENGINE_PROBE_JSON:' + json.dumps(payload), flush=True)"
)


def _extract_probe_payload(lines: list[str]) -> dict[str, str]:
    for line in reversed(lines):
        if line.startswith("SRA_ENGINE_PROBE_JSON:"):
            raw = line.split("SRA_ENGINE_PROBE_JSON:", 1)[1].strip()
            parsed = json.loads(raw)
            if isinstance(parsed, dict):
                return {str(k): str(v) for k, v in parsed.items()}
    return {}


def verify_managed_engine(
    *,
    progress: Callable[[str], None] | None = None,
    runner: Callable[..., tuple[int, list[str]]] | None = None,
) -> dict[str, Any]:
    """在独立离线子进程中验证托管 Docling 引擎与 RapidOCR/PyTorch CPU 运行时。"""
    py_exe = engine_python_executable()
    if not py_exe.is_file():
        raise RuntimeError(
            "尚未安装独立托管 Docling 引擎，请先点击「一键安装 / 更新 Docling 引擎（CPU 版）」。"
        )
    run = runner or _default_command_runner
    env = _engine_install_env(offline=True)
    _emit(progress, "正在独立离线进程中验证本地 Docling 引擎（PyTorch CPU / RapidOCR / PDFium）…")
    code, lines = run(
        [str(py_exe), "-c", _VERIFY_PROBE_SCRIPT],
        env=env,
        progress=progress,
        stage_label="引擎自检",
    )
    if code != 0:
        raise RuntimeError(
            f"本地 Docling 引擎自检失败（退出码 {code}）。请重新安装引擎或检查磁盘空间与网络代理。"
            + _safe_diagnostic_tail(lines)
        )
    probe = _extract_probe_payload(lines)
    docling_ver = probe.get("docling_version", "").strip()
    if not docling_ver:
        raise RuntimeError("本地 Docling 引擎自检未返回有效的 Docling 版本信息。")

    previous = read_engine_state()
    now = datetime.now(timezone.utc).isoformat()
    state = {
        "verified": True,
        "docling_version": docling_ver,
        "torch_version": probe.get("torch_version", ""),
        "python_version": probe.get("python_version", ""),
        "python_executable": str(py_exe.resolve()),
        "mirror_preset": str(previous.get("mirror_preset", "default") or "default"),
        "custom_pypi_index": str(previous.get("custom_pypi_index", "") or ""),
        "installed_at": str(previous.get("installed_at", "") or now),
        "verified_at": now,
    }
    _write_engine_state(state)
    _emit(
        progress,
        f"本地 Docling 引擎验证通过：docling {docling_ver}（torch {state['torch_version'] or 'cpu'}）。",
    )
    return engine_status()


def install_managed_engine(
    *,
    mirror_preset: str = "default",
    custom_pypi_index: str = "",
    progress: Callable[[str], None] | None = None,
    runner: Callable[..., tuple[int, list[str]]] | None = None,
) -> dict[str, Any]:
    """在 `user_root()/engine/docling/venv` 安装独立 CPU-only Docling 运行时并自检。"""
    preset = validate_mirror_preset(mirror_preset)
    custom_index = validate_custom_pypi_index(custom_pypi_index)
    if not _ENGINE_LOCK.acquire(blocking=False):
        raise RuntimeError("已有本地 Docling 引擎安装或清理任务正在运行，请稍候。")
    try:
        env = _engine_install_env(offline=False)
        preset_cfg = MIRROR_PRESETS[preset]
        pypi_index = custom_index or preset_cfg["pypi_index"]
        torch_index = preset_cfg["torch_index"]

        root_dir = engine_directory()
        venv_dir = engine_venv_dir()
        py_exe = engine_python_executable(venv_dir)
        root_dir.mkdir(parents=True, exist_ok=True)
        uv_cache_dir = Path(env["UV_CACHE_DIR"])
        pip_cache_dir = Path(env["PIP_CACHE_DIR"])
        uv_cache_dir.mkdir(parents=True, exist_ok=True)
        pip_cache_dir.mkdir(parents=True, exist_ok=True)

        # 仅在走内置执行器时绑定目录字节监控，完全保持外部/测试自定义 runner 的 4 参签名兼容
        run = runner or functools.partial(
            _default_command_runner,
            watch_dirs=(uv_cache_dir, pip_cache_dir, venv_dir),
        )

        # 安装开始前先清除旧 verified 标记，防止中途失败留下假就绪状态
        previous = read_engine_state()
        if previous:
            _write_engine_state({**previous, "verified": False})

        uv_exe = find_uv_executable()
        if uv_exe is not None:
            _emit(progress, f"[1/4] 正在使用 uv 创建独立 Python 3.12 解析环境（源：{preset_cfg['label']}）…")
            steps = [
                (
                    "创建虚拟环境",
                    [str(uv_exe), "venv", "--python", "3.12", "--clear", str(venv_dir)],
                ),
                (
                    "安装 PyTorch CPU 运行时",
                    [
                        str(uv_exe),
                        "pip",
                        "install",
                        "--python",
                        str(py_exe),
                        "--index-url",
                        torch_index,
                        *TORCH_CPU_PACKAGES,
                    ],
                ),
                (
                    f"安装 Docling {PINNED_DOCLING_VERSION} 与 RapidOCR",
                    [
                        str(uv_exe),
                        "pip",
                        "install",
                        "--python",
                        str(py_exe),
                        "--index-url",
                        pypi_index,
                        "--extra-index-url",
                        torch_index,
                        # uv 默认 first-index 且 extra-index 优先；PyTorch CPU 源镜像的旧版公共依赖
                        # （如 pillow）会与 docling 冲突，显式启用 unsafe-best-match 允许跨源匹配最佳版本，
                        # 同时保留上一步已安装的 CPU-only torch/torchvision 不被升级替换。
                        "--index-strategy",
                        "unsafe-best-match",
                        *CORE_ENGINE_PACKAGES,
                    ],
                ),
            ]
        elif not getattr(sys, "frozen", False):
            _emit(progress, f"[1/4] 未检测到 uv，改用本地 Python venv + pip 安装（源：{preset_cfg['label']}）…")
            steps = [
                (
                    "创建虚拟环境",
                    [sys.executable, "-m", "venv", "--clear", str(venv_dir)],
                ),
                (
                    "安装 PyTorch CPU 运行时",
                    [
                        str(py_exe),
                        "-m",
                        "pip",
                        "install",
                        "--no-input",
                        "--index-url",
                        torch_index,
                        *TORCH_CPU_PACKAGES,
                    ],
                ),
                (
                    f"安装 Docling {PINNED_DOCLING_VERSION} 与 RapidOCR",
                    [
                        str(py_exe),
                        "-m",
                        "pip",
                        "install",
                        "--no-input",
                        "--index-url",
                        pypi_index,
                        "--extra-index-url",
                        torch_index,
                        *CORE_ENGINE_PACKAGES,
                    ],
                ),
            ]
        else:
            raise RuntimeError(
                "未找到随包 uv 工具，无法在打包版中创建独立 Python 引擎环境。"
                "请重新安装最新版 SRA Desktop，或先安装 uv 后重试。"
            )

        for idx, (label, command) in enumerate(steps, start=1):
            step_cb = _step_progress(progress, idx, 4)
            _emit(step_cb, f"{label}：开始执行…")
            code, lines = run(command, env=env, progress=step_cb, stage_label=label)
            if code != 0:
                raise RuntimeError(
                    f"本地 Docling 引擎在「[{idx}/4] {label}」阶段失败（退出码 {code}）。"
                    "请检查「网络代理」设置或切换国内镜像后重试。"
                    + _safe_diagnostic_tail(lines)
                )

        now = datetime.now(timezone.utc).isoformat()
        _write_engine_state(
            {
                "verified": False,
                "mirror_preset": preset,
                "custom_pypi_index": custom_index,
                "installed_at": now,
                "python_executable": str(py_exe.resolve()),
            }
        )
        return verify_managed_engine(
            progress=_step_progress(progress, 4, 4),
            runner=runner,
        )
    finally:
        _ENGINE_LOCK.release()


def uninstall_managed_engine() -> dict[str, Any]:
    """安全删除 SRA 独立托管引擎目录，不影响研究数据、PDF 与内置开发环境。"""
    if not _ENGINE_LOCK.acquire(blocking=False):
        raise RuntimeError("已有本地 Docling 引擎任务正在运行，请稍后再试。")
    try:
        base = user_engine_dir().resolve()
        target = engine_directory().resolve()
        if base not in target.parents:
            raise ValueError("Refusing to remove engine directory outside SRA engine root.")
        if target.is_symlink():
            raise ValueError("Refusing to remove symlinked engine directory.")
        if target.exists():
            shutil.rmtree(target)
        engine_state_path().unlink(missing_ok=True)
        return engine_status()
    finally:
        _ENGINE_LOCK.release()
