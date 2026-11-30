"""One-shot Docling model download / offline verification worker.

This module can execute in a normal Python interpreter or be dispatched by a
PyInstaller runtime hook, before the bundled desktop server entrypoint runs.
"""
from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path


def _minimal_pdf() -> bytes:
    content = b"BT /F1 16 Tf 35 145 Td (SRA test page for offline Docling) Tj ET"
    objects = [
        b"<< /Type /Catalog /Pages 2 0 R >>",
        b"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        b"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 220] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
        b"<< /Length " + str(len(content)).encode() + b" >>\nstream\n" + content + b"\nendstream",
        b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
    ]
    pdf = bytearray(b"%PDF-1.4\n")
    offsets = [0]
    for i, obj in enumerate(objects, start=1):
        offsets.append(len(pdf))
        pdf.extend(f"{i} 0 obj\n".encode() + obj + b"\nendobj\n")
    xref = len(pdf)
    pdf.extend(b"xref\n0 6\n0000000000 65535 f \n")
    for offset in offsets[1:]:
        pdf.extend(f"{offset:010d} 00000 n \n".encode())
    pdf.extend(b"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n" + str(xref).encode() + b"\n%%EOF\n")
    return bytes(pdf)


def _directory_bytes_fast(root: Path) -> int:
    """轻量统计下载目录当前已写入字节数，容忍并发写入中的临时文件。"""
    if not root.exists():
        return 0
    total = 0
    visited = 0
    stack = [root]
    while stack and visited < 4000:
        current = stack.pop()
        try:
            with os.scandir(current) as entries:
                for entry in entries:
                    visited += 1
                    if visited >= 4000:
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


def download(output_dir: Path, *, formula: bool) -> None:
    from docling.utils.model_downloader import download_models
    import threading
    import time

    print("SRA stage: 正在下载布局分析、表格结构、RapidOCR" + (" 与公式" if formula else "") + "离线模型权重…", flush=True)
    stop = threading.Event()
    started = time.monotonic()
    baseline = _directory_bytes_fast(output_dir)

    def heartbeat() -> None:
        while not stop.wait(3.5):
            elapsed = int(time.monotonic() - started)
            mm, ss = divmod(elapsed, 60)
            current = _directory_bytes_fast(output_dir)
            delta_mb = max(0, current - baseline) / (1024 * 1024)
            total_mb = current / (1024 * 1024)
            if delta_mb >= 0.1:
                print(
                    f"SRA stage: 离线权重下载中（已用时 {mm:02d}:{ss:02d}，本次新增 {delta_mb:.1f} MB / 目录共 {total_mb:.1f} MB）",
                    flush=True,
                )
            else:
                print(
                    f"SRA stage: 离线权重下载中（已用时 {mm:02d}:{ss:02d}，目录共 {total_mb:.1f} MB，等待远端响应…）",
                    flush=True,
                )

    monitor = threading.Thread(target=heartbeat, daemon=True)
    monitor.start()
    try:
        download_models(
            output_dir=output_dir, force=False, progress=False,
            with_layout=True, with_tableformer=True, with_rapidocr=True,
            rapidocr_models=["onnxruntime:ch"], with_code_formula=formula,
            with_picture_classifier=False,
        )
    finally:
        stop.set()
        monitor.join(timeout=1)
    print("SRA stage: 离线权重下载完成，准备进入离线自检…", flush=True)


def verify(output_dir: Path, *, formula: bool) -> None:
    from tempfile import TemporaryDirectory
    from docling.datamodel.base_models import InputFormat
    from docling.datamodel.pipeline_options import PdfPipelineOptions, RapidOcrOptions, OcrMode, TableFormerMode
    from docling.document_converter import DocumentConverter, PdfFormatOption
    import os

    if os.getenv("HF_HUB_OFFLINE") != "1":
        raise RuntimeError("Offline verification is not enabled")
    options = PdfPipelineOptions(artifacts_path=output_dir)
    options.do_ocr = True
    options.ocr_options = RapidOcrOptions(backend="onnxruntime", lang=["ch"], mode=OcrMode.FULL_PAGE)
    options.do_table_structure = True
    options.table_structure_options.mode = TableFormerMode.ACCURATE
    if formula:
        options.do_formula_enrichment = True
    converter = DocumentConverter(format_options={InputFormat.PDF: PdfFormatOption(pipeline_options=options)})
    print("SRA stage: offline Docling PDF/OCR verification", flush=True)
    with TemporaryDirectory(prefix="sra-model-check-") as folder:
        path = Path(folder) / "verification.pdf"
        path.write_bytes(_minimal_pdf())
        result = converter.convert(path)
        if len(getattr(result.document, "pages", {}) or {}) != 1:
            raise RuntimeError("Docling offline verification did not return the expected PDF page")
        status = str(result.status).lower()
        if "success" not in status:
            raise RuntimeError("Docling offline conversion did not report success")
    print("SRA stage: OFFLINE_VERIFIED", flush=True)


def main(argv: list[str] | None = None) -> int:
    # Windows 中文环境下受控子进程管道默认可能为 GBK，强制切 UTF-8 与父进程解码一致
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if callable(reconfigure):
            try:
                reconfigure(encoding="utf-8", errors="replace")
            except OSError:
                pass
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("download", "verify"))
    parser.add_argument("directory", type=Path)
    parser.add_argument("--formula", action="store_true")
    args = parser.parse_args(argv)
    if args.action == "download":
        download(args.directory, formula=args.formula)
    else:
        verify(args.directory, formula=args.formula)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
