"""Run with python server.py. Deliberately single-process and loopback-only."""
import asyncio
import logging
import os
import re
import secrets
from contextlib import asynccontextmanager
from uuid import uuid4

import httpx
import uvicorn
from fastapi import Depends, FastAPI, Header, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

from contracts import Result, Snapshot, Status
from inference import Infer, Ollama, fixture
from jobs import JobError, Queue

MAX_BYTES = 64 * 1024
auth = HTTPBearer(auto_error=False)


def create_app(token: str, model: str | None = None, infer: Infer | None = None, **limits) -> FastAPI:
    if not re.fullmatch(r"[a-zA-Z0-9_-]{32,128}", token):
        raise ValueError("Set a fresh session token (32-128 URL-safe characters).")
    if model and not re.fullmatch(r"[A-Za-z0-9._:-]{1,96}", model):
        raise ValueError("Only a local Ollama model name is supported.")

    async def expire(queue: Queue):
        while True:
            await asyncio.sleep(30)
            queue.purge()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        async with httpx.AsyncClient(trust_env=False, follow_redirects=False, timeout=90) as client:
            adapter = infer or (Ollama(client, model) if model else fixture)
            queue = app.state.jobs = Queue(adapter, model or "offline-fixture", **limits)
            janitor = asyncio.create_task(expire(queue))
            try:
                yield
            finally:
                janitor.cancel()
                await asyncio.gather(janitor, return_exceptions=True)
                await queue.close()

    app = FastAPI(title="AIGeekTuner local analysis", version="1.0", lifespan=lifespan,
                  docs_url=None, redoc_url=None)

    def error(request: Request, code: str, status: int):
        return JSONResponse({"error": code, "trace_id": request.state.trace_id}, status_code=status)

    @app.middleware("http")
    async def guard(request: Request, call_next):
        request.state.trace_id = uuid4().hex
        if request.method == "POST":
            length = request.headers.get("content-length", "")
            if "transfer-encoding" in request.headers or not length.isdecimal() or len(length) > 10:
                return error(request, "length_required", 411)
            if int(length) > MAX_BYTES:
                return error(request, "payload_too_large", 413)
        response = await call_next(request)
        response.headers["X-Trace-Id"] = request.state.trace_id
        response.headers["Cache-Control"] = "no-store"
        return response

    @app.exception_handler(RequestValidationError)
    async def validation(request: Request, _: RequestValidationError):
        return error(request, "invalid_request", 422)

    @app.exception_handler(JobError)
    async def job_error(request: Request, exc: JobError):
        return error(request, exc.code, exc.status)

    async def authorize(credentials: HTTPAuthorizationCredentials | None = Depends(auth)):
        if credentials is None or not secrets.compare_digest(credentials.credentials.encode(), token.encode()):
            raise JobError("unauthorized", 401)

    private = [Depends(authorize)]

    @app.get("/health")
    async def health():
        return {"status": "ok", "version": 1, "mode": "ollama" if model else "fixture"}

    @app.post("/v1/diagnoses", status_code=202, dependencies=private)
    async def submit(request: Request, snapshot: Snapshot,
                     idempotency_key: str = Header(pattern=r"^[a-zA-Z0-9_-]{16,80}$"),
                     x_retry_only: str | None = Header(default=None, pattern="^1$")) -> Status:
        if infer is None and snapshot.demo != (not model):
            raise JobError("mode_mismatch", 409)
        return app.state.jobs.submit(idempotency_key, request.state.trace_id, snapshot,
                                     retry_only=x_retry_only == "1").status()

    @app.post("/v1/submissions/cancel", dependencies=private)
    async def cancel_submission(idempotency_key: str = Header(pattern=r"^[a-zA-Z0-9_-]{16,80}$")) -> Status:
        # 无需任务编号。此接口永远不创建任务，键也不进入 URL 或访问日志。
        return app.state.jobs.cancel_submission(idempotency_key).status()

    @app.get("/v1/diagnoses/{job_id}", dependencies=private)
    async def status(job_id: str) -> Status:
        return app.state.jobs.get(job_id).status()

    @app.get("/v1/diagnoses/{job_id}/result", dependencies=private)
    async def result(job_id: str) -> Result:
        job = app.state.jobs.get(job_id)
        if not job.result:
            raise JobError(job.error or "result_unavailable", 409)
        return job.result

    @app.post("/v1/diagnoses/{job_id}/cancel", dependencies=private)
    async def cancel(job_id: str) -> Status:
        return app.state.jobs.cancel(job_id).status()

    @app.get("/v1/metrics", dependencies=private)
    async def metrics():
        queue = app.state.jobs
        queue.purge()
        return {"running": len(queue.running), "queued": len(queue.pending),
                "retained": len(queue.history), "inference_calls": queue.inference_calls,
                "totals": dict(queue.totals)}

    return app


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(message)s")
    service = create_app(os.environ.get("AIGEEKTUNER_SERVICE_TOKEN", ""),
                         os.environ.get("AIGEEKTUNER_OLLAMA_MODEL") or None)
    uvicorn.run(service, host="127.0.0.1", port=int(os.getenv("AIGEEKTUNER_SERVICE_PORT", "18765")),
                access_log=False, proxy_headers=False)
