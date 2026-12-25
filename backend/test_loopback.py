"""Prove backpressure over an actual ephemeral loopback socket, without a model."""
import asyncio
import json
import secrets
import socket
from pathlib import Path

import httpx
import uvicorn

from inference import fixture
from server import create_app

ENDPOINT = "/v1/diagnoses"


async def exercise():
    release = asyncio.Event()
    active = peak = 0
    token = secrets.token_urlsafe(32)
    sample = json.loads(Path(__file__).with_name("sample.json").read_text("utf-8"))

    async def gated(snapshot):
        nonlocal active, peak
        active += 1
        peak = max(active, peak)
        try:
            await release.wait()
            return await fixture(snapshot)
        finally:
            active -= 1

    app = create_app(token, infer=gated)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
        server = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=port, access_log=False,
                                              log_level="error", proxy_headers=False))
        serving = asyncio.create_task(server.serve(sockets=[listener]))
        try:
            async with asyncio.timeout(10):
                while not server.started:
                    if serving.done():
                        await serving
                        raise RuntimeError("local server did not start")
                    await asyncio.sleep(0.01)
                async with httpx.AsyncClient(base_url=f"http://127.0.0.1:{port}", trust_env=False,
                                             headers={"Authorization": f"Bearer {token}"}) as client:
                    def submit(index):
                        return client.post(ENDPOINT, json=sample,
                                           headers={"Idempotency-Key": f"loopback-fixture-{index}"})

                    # 同一请求并发重试，只占用一个推理槽。
                    retry = await asyncio.gather(*(submit(0) for _ in range(12)))
                    assert all(r.status_code == 202 for r in retry)
                    assert len({r.json()["id"] for r in retry}) == 1
                    first = retry[0].json()["id"]
                    burst = await asyncio.gather(*(submit(i) for i in range(1, 12)))
                    queued = [r.json()["id"] for r in burst if r.status_code == 202]
                    assert len(queued) == 4
                    assert sum(r.status_code == 429 for r in burst) == 7
                    before = (await client.get("/v1/metrics")).json()
                    assert before["running"] == 1 and before["queued"] == 4
                    assert (await client.post(f"{ENDPOINT}/{first}/cancel")).json()["state"] == "cancelled"
                    release.set()
                    while True:
                        after = (await client.get("/v1/metrics")).json()
                        if after["running"] == after["queued"] == 0:
                            break
                        await asyncio.sleep(0.01)
                    assert after["totals"] == {"submitted": 5, "reused": 11, "rejected": 7,
                                               "cancelled": 1, "succeeded": 4}
                    for job in queued:
                        response = await client.get(f"{ENDPOINT}/{job}/result")
                        assert response.status_code == 200 and response.json()["id"] == job
                    assert peak == 1 and active == 0
                    return {"transport": "loopback HTTP", "inference": "gated fixture", "peak": peak,
                            "before_release": before, "after_drain": after}
        finally:
            release.set()
            server.should_exit = True
            await asyncio.wait_for(serving, 5)


def test_bounded_http_burst():
    asyncio.run(exercise())


if __name__ == "__main__":
    print(json.dumps(asyncio.run(exercise()), indent=2))
