"""Real download/verification orchestration using a child interpreter or frozen EXE."""
from __future__ import annotations

import os
import queue
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Callable

from . import docling_engine
from .model_runtime import commit_verified_download, models_directory, state_report
from .network_settings import download_environment

_RUNNING = threading.Lock()


def worker_command(action: str, *, directory: Path, formula: bool) -> list[str]:
    if action not in {"download", "verify"}:
        raise ValueError("Invalid model worker action")
    if docling_engine.embedded_docling_version() is None:
        if docling_engine.managed_engine_ready():
            command = [
                str(docling_engine.engine_python_executable()),
                "-m",
                "sociology_research.model_center_worker",
                action,
                str(directory),
            ]
        else:
            raise RuntimeError(
                "尚未安装本地 Docling 解析引擎，无法下载或验证离线权重。"
                "请先在「模型配置中心 → Docling / 增强」点击「一键安装 / 更新 Docling 引擎（CPU 版）」。"
            )
    elif getattr(sys, "frozen", False):
        command = [sys.executable, "--sra-model-worker", action, str(directory)]
    else:
        command = [sys.executable, "-m", "sociology_research.model_center_worker", action, str(directory)]
    if formula:
        command.append("--formula")
    return command


def _safe_worker_diagnostic_tail(lines: list[str], *, limit: int = 2) -> str:
    """从子进程失败输出中提取脱敏诊断摘要，严格过滤可能含凭据或签名令牌的 URL 行。"""
    safe: list[str] = []
    for raw in lines:
        line = raw.strip()
        if not line or line.startswith("SRA stage:"):
            continue
        lowered = line.lower()
        if (
            "http://" in lowered
            or "https://" in lowered
            or "@" in line
            or "bearer " in lowered
            or "authorization" in lowered
            or "api_key" in lowered
            or "token=" in lowered
        ):
            continue
        safe.append(line[:180])
    if not safe:
        return ""
    return " 诊断摘要：" + " | ".join(safe[-limit:])


def _run_worker(action: str, *, directory: Path, formula: bool, progress: Callable[[str], None]) -> None:
    env = download_environment(offline=(action == "verify"))
    pkg_root = docling_engine.worker_package_root()
    if pkg_root is not None and (not getattr(sys, "frozen", False) or docling_engine.embedded_docling_version() is None):
        env["PYTHONPATH"] = str(pkg_root) + os.pathsep + env.get("PYTHONPATH", "")
    args = worker_command(action, directory=directory, formula=formula)
    # No shell or remote commands; the worker sees only a known local model path.
    with subprocess.Popen(args, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace") as child:
        safe_steps: list[str] = []
        recent_lines: list[str] = []
        assert child.stdout is not None
        line_queue: queue.Queue[str | None] = queue.Queue()

        def _pump() -> None:
            try:
                assert child.stdout is not None
                for raw in child.stdout:
                    line_queue.put(raw)
            except Exception:
                pass
            finally:
                line_queue.put(None)

        reader = threading.Thread(target=_pump, daemon=True)
        reader.start()
        started = time.monotonic()
        last_check = started
        try:
            eof = False
            while not eof:
                try:
                    line = line_queue.get(timeout=0.5)
                except queue.Empty:
                    now = time.monotonic()
                    # 子进程下载阶段每 3.5s 会汇报精确增量字节；仅在超过 8s 无输出时（如离线校验或阻塞等待）
                    # 由父进程发射保底心跳并触发取消检查点，避免父子进程重复刷屏
                    if now - last_check >= 8.0:
                        elapsed = int(now - started)
                        mm, ss = divmod(elapsed, 60)
                        label = "离线模型验证" if action == "verify" else "离线权重下载"
                        progress(f"{label}进行中（已用时 {mm:02d}:{ss:02d}）…")
                        last_check = time.monotonic()
                    continue
                if line is None:
                    eof = True
                    continue
                stripped = line.strip()
                if stripped:
                    recent_lines.append(stripped[:240])
                    if len(recent_lines) > 30:
                        recent_lines.pop(0)
                # Never forward raw third-party errors/URLs (could contain signed URLs or tokens).
                if line.startswith("SRA stage:"):
                    step = stripped[:180]
                    safe_steps.append(step)
                    display = step.split("SRA stage:", 1)[1].strip()
                    if display and display != "OFFLINE_VERIFIED":
                        progress(display)
                    last_check = time.monotonic()
            code = child.wait()
        except BaseException:
            # 任务被取消或出现异常中断时，主动终止子进程避免残留下载/验证孤儿进程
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
    if code != 0:
        action_label = "下载" if action == "download" else "离线验证"
        raise RuntimeError(
            f"Docling 模型{action_label}失败（子进程退出码 {code}）。"
            "请检查网络代理、Hugging Face 连通性、磁盘空间或重新更新本地 Docling 引擎。"
            + _safe_worker_diagnostic_tail(recent_lines)
        )
    if action == "verify" and "SRA stage: OFFLINE_VERIFIED" not in safe_steps:
        raise RuntimeError("离线模型校验未返回成功标记（OFFLINE_VERIFIED）。")


def download_and_verify(*, formula: bool, download: bool, progress: Callable[[str], None]) -> dict:
    if not _RUNNING.acquire(blocking=False):
        raise RuntimeError("已有 Docling 模型下载或验证任务正在运行，请稍候。")
    try:
        directory = models_directory()
        directory.mkdir(parents=True, exist_ok=True)
        if download:
            progress("正在启动独立进程下载 Docling 离线模型权重…")
            _run_worker("download", directory=directory, formula=formula, progress=progress)
        progress("正在启动独立离线进程校验 PDF/OCR 解析能力…")
        _run_worker("verify", directory=directory, formula=formula, progress=progress)
        commit_verified_download(formula=formula)
        progress("Docling 离线模型验证通过，后续导入将优先使用本地离线目录。")
        return state_report(formula=formula)
    finally:
        _RUNNING.release()
