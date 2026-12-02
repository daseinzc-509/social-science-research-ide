"""批量导入 / 批量分析逐篇进度追踪与长耗时任务防误判超时回归测试。"""

from __future__ import annotations

import time
from pathlib import Path
from types import SimpleNamespace
from xml.etree import ElementTree as ET

from sociology_research.api.schemas import JobSnapshot
from sociology_research.services.analysis import AnalysisService
from sociology_research.services.jobs import JobService
from sociology_research.services.papers import PaperService

ROOT = Path(__file__).resolve().parents[1]


def _wait_terminal(jobs: JobService, job_id: str, timeout: float = 5.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        snap = jobs.get(job_id)
        if snap and snap["status"] in {"done", "error", "cancelled"}:
            return snap
        time.sleep(0.02)
    raise AssertionError(f"job {job_id} did not finish within {timeout}s")


def test_job_service_structured_items_and_sse_version_bumps():
    jobs = JobService()
    assert jobs._max_messages >= 800
    job = jobs.create("batch-import")
    _, v0 = jobs.get_with_version(job.id)

    jobs.set_items(
        job.id,
        [
            {"index": 1, "total": 2, "name": "a.pdf", "status": "pending", "detail": "排队"},
            {"index": 2, "total": 2, "name": "b.pdf", "status": "pending", "detail": "排队"},
        ],
    )
    snap1, v1 = jobs.get_with_version(job.id)
    assert snap1 is not None and v1 > v0
    assert len(snap1["items"]) == 2
    assert snap1["items"][0]["status"] == "pending"

    jobs.update_item(job.id, 1, status="running", detail="Docling 版面与 OCR 解析中…")
    snap2, v2 = jobs.get_with_version(job.id)
    assert snap2 is not None and v2 > v1
    assert snap2["items"][0]["status"] == "running"
    assert "Docling" in snap2["items"][0]["detail"]

    jobs.mark_remaining_cancelled(job.id)
    snap3, v3 = jobs.get_with_version(job.id)
    assert snap3 is not None and v3 > v2
    assert [item["status"] for item in snap3["items"]] == ["cancelled", "cancelled"]


def test_batch_import_tracks_per_file_progress_statuses_and_cancellation(tmp_path):
    jobs = JobService()
    fake_repo = SimpleNamespace(
        get_project=lambda pid: None,
        attach_paper_to_project_if_absent=lambda pid, paper_id: False,
    )

    class FakeImportPipeline:
        def __init__(self, data_dir, repository, *, progress=None):
            self._progress = progress

        def import_pdf(self, path: Path):
            if self._progress:
                self._progress("Docling: converting with layout / standard OCR...")
            if path.name == "bad.pdf":
                raise RuntimeError("corrupt PDF stream")
            if path.name == "dup.pdf":
                rec = SimpleNamespace(id="p-dup", page_count=12, parse_status="ok")
                return rec, SimpleNamespace(warnings=[]), False
            rec = SimpleNamespace(id="p-ok", page_count=18, parse_status="ok")
            return rec, SimpleNamespace(warnings=[]), True

    service = PaperService(
        tmp_path,
        fake_repo,  # type: ignore[arg-type]
        jobs,
        import_pipeline_factory=FakeImportPipeline,  # type: ignore[arg-type]
    )
    pdf_bytes = b"%PDF-1.4\n% minimal stub\n%%EOF\n"
    job_id = service.start_batch_import(
        [
            ("ok.pdf", pdf_bytes),
            ("dup.pdf", pdf_bytes),
            ("bad.pdf", pdf_bytes),
            ("empty.pdf", b""),
        ]
    )
    final = _wait_terminal(jobs, job_id)
    assert final["status"] == "done"
    items_by_name = {item["name"]: item for item in final["items"]}
    assert set(items_by_name) == {"ok.pdf", "dup.pdf", "bad.pdf", "empty.pdf"}
    assert items_by_name["ok.pdf"]["status"] == "done"
    assert items_by_name["ok.pdf"]["paper_id"] == "p-ok"
    assert "18 页" in items_by_name["ok.pdf"]["detail"]
    assert items_by_name["dup.pdf"]["status"] == "duplicate"
    assert items_by_name["bad.pdf"]["status"] == "failed"
    assert "corrupt PDF stream" in items_by_name["bad.pdf"]["detail"]
    assert items_by_name["empty.pdf"]["status"] == "rejected"

    # 测试取消：第 1 篇结束后，第 2 篇运行时取消，第 2、3 篇均应标记为 cancelled
    class SlowImportPipeline:
        def __init__(self, data_dir, repository, *, progress=None):
            self._progress = progress

        def import_pdf(self, path: Path):
            if path.name == "second.pdf":
                for _ in range(40):
                    if self._progress:
                        self._progress("Docling: converting (15s elapsed)...")
                    time.sleep(0.05)
            return SimpleNamespace(id=f"id-{path.name}", page_count=5, parse_status="ok"), SimpleNamespace(warnings=[]), True

    cancel_service = PaperService(
        tmp_path,
        fake_repo,  # type: ignore[arg-type]
        jobs,
        import_pipeline_factory=SlowImportPipeline,  # type: ignore[arg-type]
    )
    cancel_job_id = cancel_service.start_batch_import(
        [("first.pdf", pdf_bytes), ("second.pdf", pdf_bytes), ("third.pdf", pdf_bytes)]
    )
    deadline = time.monotonic() + 5.0
    while time.monotonic() < deadline:
        snap = jobs.get(cancel_job_id)
        if snap and any(i["name"] == "second.pdf" and i["status"] == "running" for i in snap["items"]):
            break
        time.sleep(0.02)
    jobs.cancel(cancel_job_id)
    cancelled = _wait_terminal(jobs, cancel_job_id)
    assert cancelled["status"] == "cancelled"
    c_items = {item["name"]: item for item in cancelled["items"]}
    assert c_items["first.pdf"]["status"] == "done"
    assert c_items["second.pdf"]["status"] == "cancelled"
    assert c_items["third.pdf"]["status"] == "cancelled"


def test_batch_analysis_tracks_per_paper_progress():
    jobs = JobService()
    papers = {
        "p1": SimpleNamespace(id="p1", original_name="paper_one.pdf"),
        "p2": SimpleNamespace(id="p2", original_name="paper_two.pdf"),
    }
    fake_repo = SimpleNamespace(
        get_paper=lambda pid: papers.get(pid),
        get_card=lambda pid: None,
        list_papers=lambda: list(papers.values()),
    )

    class FakePipeline:
        def __init__(self, repository, *, progress=None):
            self._progress = progress

        def analyze(self, paper_id: str):
            if self._progress:
                self._progress("Lite request: sending request...")
                self._progress("Pro independent review: sending request...")
            if paper_id == "p2":
                raise RuntimeError("rate limited")
            return SimpleNamespace(paper_id=paper_id)

    service = AnalysisService(
        fake_repo,  # type: ignore[arg-type]
        jobs,
        pipeline_factory=FakePipeline,  # type: ignore[arg-type]
    )
    job_id = service.start_batch_analysis(["p1", "p2"])
    final = _wait_terminal(jobs, job_id)
    assert final["status"] == "done"
    by_name = {item["name"]: item for item in final["items"]}
    assert by_name["paper_one.pdf"]["status"] == "done"
    assert by_name["paper_two.pdf"]["status"] == "failed"
    assert "rate limited" in by_name["paper_two.pdf"]["detail"]


def test_job_snapshot_schema_includes_items_backwards_compatibly():
    legacy = JobSnapshot.model_validate(
        {
            "id": "j1",
            "kind": "import",
            "status": "done",
            "created_at": "2026-12-02T00:00:00+00:00",
        }
    )
    assert legacy.items == []

    with_items = JobSnapshot.model_validate(
        {
            "id": "j2",
            "kind": "batch-import",
            "status": "running",
            "created_at": "2026-12-02T00:00:00+00:00",
            "items": [
                {"index": 1, "total": 20, "name": "a.pdf", "status": "done", "detail": "已导入 · 12 页", "paper_id": "p1"}
            ],
        }
    )
    assert len(with_items.items) == 1
    assert with_items.items[0].index == 1
    assert with_items.items[0].total == 20


def test_desktop_client_removes_hard_20_minute_timeout_and_wires_batch_items_ui():
    desktop = ROOT / "desktop" / "SRA.Desktop"
    client = (desktop / "Services" / "SraApiClient.cs").read_text(encoding="utf-8")
    dtos = (desktop / "Models" / "ApiDtos.cs").read_text(encoding="utf-8")
    ui_models = (desktop / "Models" / "UiModels.cs").read_text(encoding="utf-8")
    vm = (desktop / "ViewModels" / "MainWindowViewModel.cs").read_text(encoding="utf-8") + "\n" + (
        desktop / "ViewModels" / "MainWindowViewModel.Workspace.cs"
    ).read_text(encoding="utf-8")
    xaml_path = desktop / "Views" / "MainWindow.axaml"
    ET.parse(xaml_path)
    xaml = xaml_path.read_text(encoding="utf-8")

    # 彻底移除写死的 20 分钟总超时，改为基于实质进展的活动超时 + 6 小时宽裕上限
    assert "did not finish within 20 minutes" not in client
    assert "FromMinutes(20)" not in client
    assert "BuildJobProgressFingerprint" in client
    assert "TimeSpan.FromHours(6)" in client
    assert "effectiveIdleTimeout" in client

    # 逐篇进度 DTO、原地更新视图模型与右侧栏清单 UI 契约
    assert "class JobItemSnapshot" in dtos and '[JsonPropertyName("items")]' in dtos
    assert "class BatchJobItemView" in ui_models
    for symbol in ("BatchJobItems", "BatchJobSummaryText", "ApplyJobSnapshot", "SyncBatchJobItems", "ClearBatchJobItems"):
        assert symbol in vm
    for binding in ("BatchJobItems", "BatchJobSummaryText", "HasBatchJobItems", "ClearBatchJobItems_Click"):
        assert binding in xaml
