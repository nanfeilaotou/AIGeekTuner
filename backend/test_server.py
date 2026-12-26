import asyncio
import json
import time

import httpx
import pytest
from fastapi.testclient import TestClient

from contracts import Snapshot
from inference import InvalidOutput, Ollama, fixture
from jobs import JobError, Queue
from server import create_app

TOKEN = "test-only-" + "a" * 32
AUTH = {"Authorization": f"Bearer {TOKEN}", "Idempotency-Key": "synthetic-case-001"}
URI = "/v1/diagnoses"
SAMPLE = {
    "version": 1, "demo": True, "frames": 361, "interval_ms": 1000,
    "query_status": "Success",
    "statistics": [{"id": "s1", "device": "d1", "metric": "gpu.core.temperature", "unit": "Celsius",
                    "samples": 355, "coverage": 98.3, "minimum": 48, "maximum": 79.5, "average": 64, "p95": 78.9}],
    "changes": [{"id": "e1", "offset_ms": 210000, "kind": "SampleGap"}],
    "incidents": [{"id": "i1", "offset_ms": 213000, "category": "DisplayDriver", "severity": "Warning",
                   "event_id": 4101}],
}


@pytest.fixture
def client():
    with TestClient(create_app(TOKEN)) as api:
        yield api


def finish(api, path):
    for _ in range(100):
        state = api.get(path, headers=AUTH).json()
        if state["state"] not in {"queued", "running"}:
            return state
        time.sleep(0.01)
    pytest.fail("job did not finish")


def test_openapi_and_auth(client):
    assert set(client.get("/openapi.json").json()["paths"]) == {
        "/health", URI, URI + "/{job_id}", URI + "/{job_id}/result", URI + "/{job_id}/cancel",
        "/v1/submissions/cancel", "/v1/metrics"
    }
    assert client.get("/health").json()["mode"] == "fixture"
    assert client.get("/v1/metrics").status_code == 401
    assert client.post(URI, json=SAMPLE, headers={**AUTH, "Authorization": "Bearer wrong"}).status_code == 401
    assert client.get(f"{URI}/missing", headers=AUTH).status_code == 404
    assert client.post(URI, json={**SAMPLE, "demo": False}, headers=AUTH).status_code == 409
    assert client.post(URI, headers=AUTH, content=b"x" * 65537).status_code == 413
    assert client.post(URI, headers=AUTH, content=iter([b"{}"])).status_code == 411


@pytest.mark.parametrize("invalid", [
    {"user_log": "private-text"}, {"frames": -2}, {"interval_ms": 0}, {"version": 2},
    {"statistics": [{**SAMPLE["statistics"][0], "maximum": 25}]},
    {"statistics": [{**SAMPLE["statistics"][0], "metric": "private-text"}]},
    {"statistics": [{**SAMPLE["statistics"][0], "id": "s2"}]},
    {"incidents": [*SAMPLE["incidents"], *SAMPLE["incidents"]]},
    {"incidents": [{**SAMPLE["incidents"][0], "details": "private-text"}]},
    {"changes": [{"id": "e1", "kind": "private-text", "offset_ms": 1}]},
])
def test_invalid_input_is_not_echoed(client, invalid):
    response = client.post(URI, json={**SAMPLE, **invalid}, headers=AUTH)
    assert response.status_code == 422
    assert "private-text" not in response.text


def test_fixture_contract_idempotency_and_logs(client, caplog):
    caplog.set_level("INFO", logger="aigeek.jobs")
    response = client.post(URI, json=SAMPLE, headers=AUTH)
    assert response.status_code == 202
    job = response.json()
    assert job["trace_id"] == response.headers["x-trace-id"]
    path = f"{URI}/{job['id']}"
    assert finish(client, path)["state"] == "succeeded"
    output = client.get(path + "/result", headers=AUTH).json()
    assert output["result"]["findings"][0]["evidenceIds"] == ["i1", "e1"]
    assert client.post(URI, json=SAMPLE, headers=AUTH).json()["id"] == job["id"]
    changed = client.post(URI, json={**SAMPLE, "frames": 400}, headers=AUTH)
    assert changed.status_code == 409
    assert client.post(path + "/cancel", headers=AUTH).json()["state"] == "succeeded"
    assert client.get("/v1/metrics", headers=AUTH).json()["totals"]["reused"] == 1
    assert TOKEN not in caplog.text and "gpu.core" not in caplog.text
    assert job["trace_id"] in caplog.text


async def slow(_):
    await asyncio.sleep(60)


def test_backpressure_and_cancellation():
    with TestClient(create_app(TOKEN, infer=slow, waiting=1, workers=1)) as api:
        def submit(number):
            return api.post(URI, json=SAMPLE, headers={**AUTH, "Idempotency-Key": f"request-number-{number:03d}"})

        first = submit(1).json()
        path = f"{URI}/{first['id']}"
        assert first["state"] == "running"
        assert api.get(path + "/result", headers=AUTH).status_code == 409
        second = submit(2).json()
        assert second["state"] == "queued"
        assert submit(3).status_code == 429
        assert api.post(f"{URI}/{second['id']}/cancel", headers=AUTH).json()["state"] == "cancelled"
        third = submit(3).json()
        assert third["state"] == "queued"
        assert api.post(path + "/cancel", headers=AUTH).json()["state"] == "cancelled"
        assert api.post(path + "/cancel", headers=AUTH).json()["state"] == "cancelled"
        assert api.get(f"{URI}/{third['id']}", headers=AUTH).json()["state"] == "running"


def test_timeout_and_expiry():
    with TestClient(create_app(TOKEN, infer=slow, timeout=0.02, retention=0.18)) as api:
        job = api.post(URI, json=SAMPLE, headers=AUTH).json()
        path = f"{URI}/{job['id']}"
        assert finish(api, path)["error"] == "inference_timeout"
        time.sleep(0.21)
        assert api.get(path, headers=AUTH).status_code == 404
        assert api.post(URI, json=SAMPLE, headers=AUTH).json()["id"] != job["id"]


def test_cancellation_before_start_and_bounded_history():
    async def run():
        queue = Queue(fixture, "fixture", keep=2)
        for i in range(10):
            job = queue.submit(str(i), str(i), Snapshot.model_validate(SAMPLE))
            queue.cancel(job.id)
            await asyncio.sleep(0)
            await asyncio.sleep(0)
        assert len(queue.history) == len(queue.by_id) == len(queue.by_key) == 2
        assert not queue.running
        with pytest.raises(JobError):
            queue.get("absent")
        await queue.close()
    asyncio.run(run())


@pytest.mark.parametrize("case", ["success", "invalid_json", "bad_id", "twice", "http_error", "too_long"])
def test_real_ollama_adapter_with_mock_transport(case):
    async def run():
        calls = []
        expected, _ = await fixture(Snapshot.model_validate(SAMPLE))

        def answer(request: httpx.Request):
            calls.append(request)
            assert str(request.url) == "http://127.0.0.1:11434/api/chat"
            body = json.loads(request.content)
            assert body["model"] == "test" and body["format"]["type"] == "object"
            content = expected.model_dump_json()
            if case == "http_error":
                return httpx.Response(503)
            if case == "too_long":
                return httpx.Response(200, content=b"x" * 300000)
            if case == "invalid_json" and len(calls) == 1:
                content = "broken"
            if case == "twice" or case == "bad_id" and len(calls) == 1:
                content = content.replace("i1", "i9")
            return httpx.Response(200, json={"message": {"content": content}})

        async with httpx.AsyncClient(transport=httpx.MockTransport(answer)) as http:
            adapter = Ollama(http, "test")
            data = Snapshot.model_validate({**SAMPLE, "demo": False})
            if case in {"http_error", "too_long", "twice"}:
                with pytest.raises((InvalidOutput, httpx.HTTPStatusError)):
                    await adapter(data)
            else:
                result, repair = await adapter(data)
                assert repair == (case != "success")
                assert result == expected
            assert len(calls) == (2 if case in {"invalid_json", "bad_id", "twice"} else 1)

    asyncio.run(run())


def test_gap_contract_preserves_cutoffs_and_rejects_invented_recovery(client):
    signal = dict(metric="gpu.core.temperature", unit="Celsius", before="HwInfo", after=None)
    gap = dict(level="Device", frames=6, last_ms=215000, resumed_ms=None, cut_left=False,
               cut_right=True, signals=[signal])
    event = {**SAMPLE["changes"][0], "device": "d1", "gap": gap}
    valid = {**SAMPLE, "changes": [event]}
    assert Snapshot.model_validate(valid).changes[0].gap.frames == 6
    for patch in (dict(level="private-text"), dict(frames=362), dict(last_ms=208000),
                  dict(resumed_ms=216000), dict(signals=[dict(signal, before="private-text")])):
        response = client.post(URI, headers=AUTH, json={**valid, "changes": [{**event, "gap": gap | patch}]})
        assert response.status_code == 422
        assert "private-text" not in response.text


def test_selected_signal_excludes_foreign_values_and_events(client):
    signal = dict(device="d1", metric="gpu.core.temperature", unit="Celsius", sources=["HwInfo"],
                  last_ms=60000, anchor_ms=30000, cut_start=False, cut_end=False)
    payload = dict(SAMPLE, frames=61, selection=signal, changes=[], incidents=[],
                   statistics=[dict(SAMPLE["statistics"][0], samples=61, coverage=100)])
    path = URI + "/" + client.post(URI, json=payload, headers=AUTH).json()["id"]
    assert finish(client, path)["state"] == "succeeded"
    analysis = client.get(path + "/result", headers=AUTH).json()["result"]
    assert "4101" not in json.dumps(analysis)
    assert analysis["findings"][0]["evidenceIds"] == ["s1"]
    for patch in (dict(selection=dict(signal, before_first=3)), dict(selection=dict(signal, device="d2")),
                  dict(incidents=SAMPLE["incidents"]),
                  dict(changes=SAMPLE["changes"]), dict(selection=dict(signal, anchor_ms=60001))):
        assert client.post(URI, json=payload | patch, headers=AUTH).status_code == 422


def test_retry_only_and_cancel_unknown_never_admit_work():
    retry = {**AUTH, "X-Retry-Only": "1"}
    cancel = "/v1/submissions/cancel"
    for _ in range(2):  # 新服务上也不得把上一个进程的找回请求当成一次新提交。
        with TestClient(create_app(TOKEN, infer=slow)) as api:
            assert api.post(URI, headers=retry, json=SAMPLE).status_code == 404
            assert api.post(cancel, headers=AUTH).status_code == 404
            assert api.post(cancel).status_code == 401
            assert api.get("/v1/metrics", headers=AUTH).json()["totals"] == {}
            first = api.post(URI, headers=AUTH, json=SAMPLE).json()
            same = api.post(URI, headers=retry, json=SAMPLE).json()
            assert first["id"] == same["id"] and first["trace_id"] == same["trace_id"]
            conflict = api.post(URI, headers=retry, json=dict(SAMPLE, frames=400))
            assert conflict.status_code == 409 and conflict.json()["error"] == "idempotency_conflict"
            answer = api.post(cancel, headers=AUTH).json()
            assert answer["state"] == "cancelled" and answer["error"] == "cancelled_running"
            assert api.post(URI, headers=retry, json=SAMPLE).json()["state"] == "cancelled"
            assert api.get("/v1/metrics", headers=AUTH).json()["totals"]["submitted"] == 1


def test_expired_retry_does_not_start_a_second_inference():
    with TestClient(create_app(TOKEN, retention=.1)) as api:
        job = api.post(URI, headers=AUTH, json=SAMPLE).json()
        assert finish(api, URI+"/"+job["id"])["state"] == "succeeded"
        assert api.post("/v1/submissions/cancel", headers=AUTH).json()["state"] == "succeeded"
        time.sleep(.15)
        assert api.post(URI, headers={**AUTH, "X-Retry-Only": "1"}, json=SAMPLE).status_code == 404
        assert api.post("/v1/submissions/cancel", headers=AUTH).status_code == 404
        metrics = api.get("/v1/metrics", headers=AUTH).json()
        assert metrics["retained"] == 0 and metrics["inference_calls"] == 1


def test_wait_deadline_expires_while_worker_is_busy_and_clears_slot():
    with TestClient(create_app(TOKEN, infer=slow, waiting=1, queue_timeout=.06)) as api:
        active = api.post(URI, headers=AUTH, json=SAMPLE).json()
        waiting = {**AUTH, "Idempotency-Key": "second-queued-task"}
        next_job = api.post(URI, headers=waiting, json=SAMPLE).json()
        assert next_job["state"] == "queued"
        result = finish(api, URI+"/"+next_job["id"])
        assert result["state"] == "timed_out" and result["error"] == "queue_timeout"
        assert api.post("/v1/submissions/cancel", headers=waiting).json() == result
        last = {**AUTH, "Idempotency-Key": "another-queued-task"}
        assert api.post(URI, headers=last, json=SAMPLE).json()["state"] == "queued"
        assert api.post("/v1/submissions/cancel", headers=last).json()["error"] == "cancelled_queued"
        assert api.get("/v1/metrics", headers=AUTH).json()["inference_calls"] == 1
        assert api.get(URI+"/"+active["id"], headers=AUTH).json()["state"] == "running"


def test_adapter_finishing_after_timeout_cannot_publish_a_late_result():
    async def late(snapshot):
        try:
            await asyncio.sleep(5)
        except asyncio.CancelledError:
            return await fixture(snapshot)  # 模拟在处理取消时返回了原本的结果。

    with TestClient(create_app(TOKEN, infer=late, timeout=.03)) as api:
        job = api.post(URI, headers=AUTH, json=SAMPLE).json()
        path = URI + "/" + job["id"]
        result = finish(api, path)
        assert result["state"] == "timed_out" and result["error"] == "inference_timeout"
        assert api.get(path + "/result", headers=AUTH).status_code == 409
        assert api.post(path + "/cancel", headers=AUTH).json() == result
        assert api.get("/v1/metrics", headers=AUTH).json()["totals"] == {"submitted": 1, "timed_out": 1}


def test_synchronous_late_result_cannot_beat_delayed_timeout_callback():
    async def blocking(snapshot):
        time.sleep(.05)  # 模拟同步解析超过预算，故意不给事件循环执行超时回调的机会。
        return await fixture(snapshot)

    with TestClient(create_app(TOKEN, infer=blocking, timeout=.01)) as api:
        job = api.post(URI, headers=AUTH, json=SAMPLE).json()
        assert finish(api, URI + "/" + job["id"])["error"] == "inference_timeout"


def test_expired_inference_keeps_its_worker_until_cleanup_completes():
    async def run():
        cleaning, release = asyncio.Event(), asyncio.Event()

        async def cleanup(snapshot):
            try:
                await asyncio.sleep(5)
            except asyncio.CancelledError:
                cleaning.set()
                await release.wait()
            return await fixture(snapshot)

        queue = Queue(cleanup, "test", timeout=.03)
        try:
            snapshot = Snapshot.model_validate(SAMPLE)
            job = queue.submit("active", "trace", snapshot)
            await asyncio.wait_for(cleaning.wait(), 2)
            assert queue.get(job.id).state == "timed_out"
            assert queue.cancel(job.id).error == "inference_timeout"
            assert queue.submit("next", "trace2", snapshot).state == "queued"
            assert len(queue.running) == 1 and queue.inference_calls == 1
        finally:
            release.set()
            await queue.close()

    asyncio.run(run())


def test_overdue_queued_job_expires_before_cancel_or_admission_even_if_timer_is_delayed():
    async def run():
        queue = Queue(slow, "test", waiting=1)
        snapshot = Snapshot.model_validate(SAMPLE)
        try:
            queue.submit("busy", "a", snapshot)
            old = queue.submit("waiting", "b", snapshot)
            # 保持事件循环在本轮，不让定时器先执行。
            old.created -= queue.queue_timeout + 1
            assert queue.cancel_submission("waiting").error == "queue_timeout"
            other = queue.submit("next", "c", snapshot)
            other.created -= queue.queue_timeout + 1
            assert queue.submit("admit", "d", snapshot).state == "queued"
            assert other.state == "timed_out"
            assert queue.totals["timed_out"] == 2 and not queue.totals["cancelled"]
        finally:
            await queue.close()

    asyncio.run(run())


def test_failed_worker_releases_slot_and_late_completion_cannot_resurrect_job():
    async def run():
        calls = 0
        running = asyncio.Event()
        release = asyncio.Event()

        async def infer(snap):
            nonlocal calls
            calls += 1
            if calls == 1:
                raise InvalidOutput
            if calls == 2:
                running.set()
                try:
                    await asyncio.sleep(10)
                except asyncio.CancelledError:
                    await release.wait()  # 模拟取消后仍要做异步清理的后端。
            return await fixture(snap)

        async with asyncio.timeout(3):
            queue = Queue(infer, "test")
            snapshot = Snapshot.model_validate(SAMPLE)
            a, b, c = [queue.submit(str(i), str(i), snapshot) for i in range(3)]
            await running.wait()
            assert a.state == "failed" and a.error == "invalid_model_output"
            assert queue.cancel(b.id).state == "cancelled"
            await asyncio.sleep(0)
            assert c.state == "queued" and len(queue.running) == 1
            release.set()
            while queue.running or queue.pending:
                await asyncio.sleep(.001)
            assert b.state == "cancelled" and b.result is None and c.state == "succeeded"
            assert queue.cancel(c.id).state == "succeeded"
            assert calls == 3 and queue.totals["cancelled"] == 1
            await queue.close()
    asyncio.run(run())
