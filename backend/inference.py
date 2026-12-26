"""Only a fixed loopback Ollama endpoint is supported. The desktop owns final safety checks."""
import json
from collections.abc import Awaitable, Callable

import httpx

from contracts import Analysis, Finding, Snapshot

Infer = Callable[[Snapshot], Awaitable[tuple[Analysis, bool]]]
MAX_RESPONSE = 256 * 1024


class InvalidOutput(Exception):
    pass


async def fixture(snapshot: Snapshot) -> tuple[Analysis, bool]:
    # Deterministic teaching mode. Never call a model for this route.
    if not snapshot.demo:
        raise InvalidOutput
    display = next((i for i in snapshot.incidents if i.category == "DisplayDriver" and i.event_id == 4101), None)
    gap = next((e for e in snapshot.changes if e.kind == "SampleGap"), None)
    if not display or not gap:
        observations = []
        if display:
            observations.append(Finding(title="显示事件", category="Stability", assessment="需核对",
                                        explanation="记录到 Display 4101。", evidenceIds=[display.id]))
        if gap:
            observations.append(Finding(title="采样缺测", category="DataQuality", assessment="读数未知",
                                        explanation="本范围内存在采样缺口。", evidenceIds=[gap.id]))
        if snapshot.statistics:
            stat = snapshot.statistics[0]
            observations.append(Finding(title="有效覆盖", category="DataQuality", assessment="统计",
                                        explanation=f"首项指标有 {stat.samples}/{snapshot.frames} 帧有效。",
                                        evidenceIds=[stat.id]))
        return Analysis(
            summary=f"本机离线回放，按当前 {snapshot.frames} 个采样时刻核对。",
            overallAssessment="InsufficientData", confidence=0,
            findings=observations, recommendations=["核对指标的来源和覆盖范围。"],
            uncertainties=["仅限已提供的观测，范围外的情况未知。"], spokenSummary="已按当前范围核对合成数据。"
        ), False
    return Analysis(
        summary="本机服务离线示例中，选定范围包含显示驱动恢复事件和采样缺口。",
        overallAssessment="Attention", confidence=0.66,
        findings=[Finding(title="驱动恢复", category="Stability", assessment="需核对",
                          explanation="本次合成记录中出现一次 Display 4101 和采样缺口。",
                          evidenceIds=[display.id, gap.id])],
        recommendations=["核对系统事件与缺口时间。"],
        uncertainties=["时间相近不能证明设备故障。"], spokenSummary="离线示例中记录到显示驱动恢复事件。"
    ), False


class Ollama:
    def __init__(self, client: httpx.AsyncClient, model: str):
        self.client = client
        self.model = model

    async def __call__(self, snapshot: Snapshot) -> tuple[Analysis, bool]:
        if snapshot.demo:
            raise InvalidOutput
        instructions = (
            "用简体中文分析匿名硬件观测。只依据输入，时间相关不说明因果，缺测不代表零。"
            "before_first 表示首次见到指标之前的帧数，不能当作传感器中断。"
            "每条发现用 evidenceIds 引用本次给出的 id。不能证明的推断写进 uncertainties。"
            "仅给低风险、可逆的检查建议。不要建议更改电压、关闭保护或执行命令。"
            "spokenSummary 用 180 字以内纯文本。输出符合 schema 的 JSON。"
        )
        for attempt in range(2):
            payload = {
                "model": self.model, "stream": False, "think": False,
                "format": Analysis.model_json_schema(),
                "messages": [{"role": "system", "content": instructions},
                             {"role": "user", "content": snapshot.model_dump_json()}],
                "options": {"temperature": 0, "num_predict": 2048},
            }
            async with self.client.stream("POST", "http://127.0.0.1:11434/api/chat", json=payload) as response:
                response.raise_for_status()
                buf = bytearray()
                async for part in response.aiter_bytes():
                    if len(buf) + len(part) > MAX_RESPONSE:
                        raise InvalidOutput
                    buf.extend(part)
            try:
                message = json.loads(buf)["message"]["content"]
                analysis = Analysis.model_validate_json(message)
                if all(set(f.evidenceIds) <= snapshot.ids for f in analysis.findings):
                    return analysis, bool(attempt)
            except (KeyError, TypeError, ValueError):
                pass
            instructions += " 上次格式或引用错误。重新输出，严格使用给定的证据编号。"
        raise InvalidOutput
