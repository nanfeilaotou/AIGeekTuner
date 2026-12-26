"""One event loop owns all state. No database sharing or background thread pool."""
import asyncio
import hashlib
import json
import logging
import time
from collections import Counter, deque
from dataclasses import dataclass, field
from uuid import uuid4

import httpx

from contracts import Result, Snapshot, State, Status
from inference import Infer, InvalidOutput

log = logging.getLogger("aigeek.jobs")


class JobError(Exception):
    def __init__(self, code: str, status: int):
        self.code, self.status = code, status


@dataclass
class Job:
    key: str
    digest: bytes
    trace: str
    snapshot: Snapshot | None
    id: str = field(default_factory=lambda: uuid4().hex)
    state: State = "queued"
    error: str | None = None
    result: Result | None = None
    created: float = field(default_factory=time.monotonic)
    finished: float | None = None
    task: asyncio.Task | None = None
    expiry: asyncio.TimerHandle | None = None

    def status(self) -> Status:
        return Status(id=self.id, state=self.state, trace_id=self.trace, error=self.error)

    def execution_overdue(self) -> bool:
        return self.state == "running" and self.expiry is not None and self.expiry.when() <= asyncio.get_running_loop().time()


class Queue:
    def __init__(self, infer: Infer, model: str, workers: int = 1, waiting: int = 4,
                 timeout: float = 90, retention: float = 900, keep: int = 64, queue_timeout: float = 20):
        if min(workers, timeout, retention, keep, queue_timeout) <= 0 or waiting < 0:
            raise ValueError("invalid capacity")
        self.infer, self.model = infer, model
        self.workers, self.waiting, self.timeout = workers, waiting, timeout
        self.retention, self.keep = retention, keep
        self.queue_timeout = queue_timeout
        self.inference_calls = 0
        self.by_id: dict[str, Job] = {}
        self.by_key: dict[str, Job] = {}
        self.pending: deque[Job] = deque()
        self.running: set[asyncio.Task] = set()
        self.history: deque[Job] = deque()
        self.totals = Counter()
        self.closing = False

    def purge(self):
        # 定时回调可能排在本轮 HTTP 请求之后。先结算已过期的等待位，再判断满队列或取消。
        now = time.monotonic()
        while self.pending and now - self.pending[0].created >= self.queue_timeout:
            self._expire_wait(self.pending[0])
        self._trim_history()

    def _trim_history(self):
        cutoff = time.monotonic() - self.retention
        while self.history and (len(self.history) > self.keep or self.history[0].finished <= cutoff):
            old = self.history.popleft()
            del self.by_id[old.id]
            del self.by_key[old.key]

    def submit(self, key: str, trace: str, snapshot: Snapshot, *, retry_only: bool = False) -> Job:
        self.purge()
        digest = hashlib.sha256(snapshot.model_dump_json().encode()).digest()
        existing = self.by_key.get(key)
        if existing:
            if existing.digest != digest:
                raise JobError("idempotency_conflict", 409)
            if existing.execution_overdue():
                self._expire_running(existing)
            self.totals["reused"] += 1
            return existing
        # 客户端只允许找回已接单任务，过期、重启或从未接单时不重新创建。
        if retry_only:
            raise JobError("submission_unknown", 404)
        if self.closing or len(self.running) >= self.workers and len(self.pending) >= self.waiting:
            self.totals["rejected"] += 1
            raise JobError("queue_full", 429)
        job = Job(key, digest, trace, snapshot)
        self.by_key[key] = self.by_id[job.id] = job
        self.pending.append(job)
        self.totals["submitted"] += 1
        self._start()
        if job.state == "queued":
            job.expiry = asyncio.get_running_loop().call_later(self.queue_timeout, self._expire_wait, job)
        return job

    def _expire_wait(self, job: Job):
        if job.state == "queued":
            self.pending.remove(job)
            self._finish(job, "timed_out", "queue_timeout")

    def _expire_running(self, job: Job):
        if job.state == "running":
            # 先固定对外可见的终态。适配器即使吞掉取消或继续清理，也只能由 _release 释放执行位。
            job.task.cancel()
            self._finish(job, "timed_out", "inference_timeout")

    def get(self, job_id: str) -> Job:
        self.purge()
        if job_id not in self.by_id:
            raise JobError("not_found", 404)
        job = self.by_id[job_id]
        if job.execution_overdue():
            self._expire_running(job)
        return job

    def _start(self):
        while not self.closing and self.pending and len(self.running) < self.workers:
            job = self.pending.popleft()
            if job.expiry:
                job.expiry.cancel()
                job.expiry = None
            if time.monotonic() - job.created >= self.queue_timeout:
                self._finish(job, "timed_out", "queue_timeout")
                continue
            job.state = "running"
            job.expiry = asyncio.get_running_loop().call_later(self.timeout, self._expire_running, job)
            task = asyncio.create_task(self._run(job))
            job.task = task
            self.running.add(task)
            task.add_done_callback(self._release)

    def _release(self, task: asyncio.Task):
        self.running.discard(task)
        self._start()

    async def _run(self, job: Job):
        try:
            snap = job.snapshot
            self.inference_calls += 1
            analysis, repaired = await self.infer(snap)
            if job.finished is not None:
                return
            if not all(set(f.evidenceIds) <= snap.ids for f in analysis.findings):
                raise InvalidOutput
            result = Result(id=job.id, model=self.model, repair_used=repaired, result=analysis)
            self._finish(job, "succeeded", result=result)
        except asyncio.CancelledError:
            self._finish(job, "cancelled")
            raise
        except (TimeoutError, httpx.TimeoutException):
            self._finish(job, "timed_out", "inference_timeout")
        except InvalidOutput:
            self._finish(job, "failed", "invalid_model_output")
        except httpx.HTTPError:
            self._finish(job, "failed", "ollama_unavailable")
        except Exception:
            self._finish(job, "failed", "internal_error")

    def _finish(self, job: Job, state: State, error: str | None = None, result: Result | None = None):
        if job.finished is not None:
            return
        if job.execution_overdue():
            # 同步解析占用事件循环时，结果可能先于超时回调返回。
            state, error, result = "timed_out", "inference_timeout", None
        if job.expiry:
            job.expiry.cancel()
            job.expiry = None
        job.finished = time.monotonic()
        job.state, job.error, job.result, job.snapshot, job.task = state, error, result, None, None
        self.totals[state] += 1
        self.history.append(job)
        self._trim_history()
        log.info(json.dumps({"trace_id": job.trace, "state": state, "error": error,
                             "duration_ms": round((job.finished - job.created) * 1000)}))

    def cancel(self, job_id: str) -> Job:
        job = self.get(job_id)
        if job.finished is None:
            reason = "cancelled_running" if job.task else "cancelled_queued"
            if job.task:
                job.task.cancel()
            else:
                self.pending.remove(job)
            # Cancellation can precede the coroutine's first line.
            self._finish(job, "cancelled", reason)
        return job

    def cancel_submission(self, key: str) -> Job:
        self.purge()
        if key not in self.by_key:
            raise JobError("submission_unknown", 404)
        return self.cancel(self.by_key[key].id)

    async def close(self):
        self.closing = True
        for job in list(self.by_id.values()):
            if job.finished is None:
                self.cancel(job.id)
        await asyncio.gather(*self.running, return_exceptions=True)
        self.by_key.clear()
        self.by_id.clear()
        self.history.clear()
