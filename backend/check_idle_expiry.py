# Exercise the service's default idle expiry without shortening TTL or polling purge-on-read.
import asyncio
import json
import secrets
import sys
import time
from pathlib import Path
from server import create_app
import httpx

async def verify():
    token = secrets.token_urlsafe(32)
    app = create_app(token)
    snapshot = json.loads(Path(__file__).with_name("sample.json").read_text(encoding="utf8"))
    async with app.router.lifespan_context(app):
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://127.0.0.1",
                                     headers={"Authorization": "Bearer " + token}) as http:
            post = await http.post("/v1/diagnoses", json=snapshot, headers={"Idempotency-Key":"idle-expiry-example-v1"})
            post.raise_for_status()
            jobid = post.json()["id"]
            queue = app.state.jobs
            async with asyncio.timeout(10):
                while queue.running or queue.pending:
                    await asyncio.sleep(.05)
            assert queue.by_id[jobid].state == "succeeded"
            assert len(queue.history) == len(queue.by_key) == 1
            assert queue.by_id[jobid].snapshot is None
            start = queue.by_id[jobid].finished
            assert queue.retention == 900
            print("started default idle retention check", file=sys.stderr, flush=True)
            async with asyncio.timeout(960):
                while jobid in queue.by_id:
                    await asyncio.sleep(1)
            elapsed = time.monotonic() - start
            assert elapsed >= 900 and not queue.by_key and not queue.history
            status = await http.get("/v1/diagnoses/" + jobid)
            assert status.status_code == 404
            retry = await http.post("/v1/diagnoses", json=snapshot,
                                    headers={"Idempotency-Key": "idle-expiry-example-v1", "X-Retry-Only": "1"})
            cancelled = await http.post("/v1/submissions/cancel", headers={"Idempotency-Key": "idle-expiry-example-v1"})
            assert retry.status_code == cancelled.status_code == 404
            assert not queue.by_id and not queue.by_key and queue.inference_calls == 1
            print(json.dumps(dict(transport="in-process ASGI", mode="fixture", idleExpirySeconds=round(elapsed, 1),
                retentionSeconds=queue.retention, remainingJobs=len(queue.by_id), remainingKeys=len(queue.by_key),
                afterExpiryStatus=status.status_code, retryOnly=retry.status_code, cancel=cancelled.status_code,
                inferenceCalls=queue.inference_calls), indent=2))

if __name__ == "__main__":
    asyncio.run(verify())
