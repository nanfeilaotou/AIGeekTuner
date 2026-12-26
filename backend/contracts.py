"""The service receives only measurements and short-lived aliases, never raw logs."""
from typing import Annotated, Literal

from pydantic import BaseModel, ConfigDict, Field, model_validator

Metric = Literal[
    "cpu.package.temperature", "cpu.total.utilization", "cpu.clock", "cpu.package.power",
    "cpu.throttling", "gpu.core.temperature", "gpu.hotspot.temperature", "gpu.memory.temperature",
    "gpu.board.power", "gpu.core.utilization", "gpu.core.clock", "gpu.memory.clock",
    "gpu.memory.used", "memory.used", "memory.utilization", "memory.clock",
    "memory.module.temperature", "storage.temperature",
]
Alias = Annotated[str, Field(pattern=r"^[sei][1-9][0-9]{0,2}$")]
Text = Annotated[str, Field(min_length=1, max_length=600)]
State = Literal["queued", "running", "succeeded", "cancelled", "failed", "timed_out"]


class Contract(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True, allow_inf_nan=False, str_strip_whitespace=True)


class Statistic(Contract):
    id: Alias
    device: Annotated[str, Field(pattern=r"^d[1-9][0-9]{0,2}$")]
    metric: Metric
    unit: Literal["Celsius", "Percent", "Watt", "Megahertz", "Volt", "Byte", "None"]
    samples: int = Field(gt=0, le=21600)
    coverage: float = Field(ge=0, le=100)
    minimum: float
    average: float
    maximum: float
    p95: float

    @model_validator(mode="after")
    def consistent(self):
        if not (self.minimum <= self.average <= self.maximum and self.minimum <= self.p95 <= self.maximum):
            raise ValueError("inconsistent statistic")
        return self


Source = Literal["HwInfo", "Aida64", "LibreHardwareMonitor"]


class Segment(Contract):
    frames: int = Field(ge=0, le=21600)
    valid: int = Field(ge=0, le=21600)
    average: float | None
    peak: float | None
    p95: float | None

    @model_validator(mode="after")
    def check_readings(self):
        values = (self.average, self.peak, self.p95)
        if self.valid > self.frames or any((v is None) != (self.valid == 0) for v in values):
            raise ValueError("inconsistent segment")
        return self


class Parts(Contract):
    before: Segment
    at: Segment
    after: Segment


class SelectedSignal(Contract):
    device: Annotated[str, Field(pattern=r"^d[1-9][0-9]{0,2}$")]
    metric: Metric
    unit: Literal["Celsius", "Percent", "Watt", "Megahertz", "Volt", "Byte", "None"]
    sources: list[Source] = Field(max_length=3)
    last_ms: int = Field(ge=0)
    anchor_ms: int | None = Field(ge=0)
    anchor_id: Alias | None = None
    before_first: int = Field(default=0, ge=0, le=21600)
    parts: Parts | None = None
    cut_start: bool
    cut_end: bool


class MissingSignal(Contract):
    metric: Metric
    unit: Literal["Celsius", "Percent", "Watt", "Megahertz", "Volt", "Byte", "None"]
    before: Source | None
    after: Source | None


class Gap(Contract):
    level: Literal["Capture", "Device", "Metric"]
    frames: int = Field(ge=1, le=21600)
    last_ms: int
    resumed_ms: int | None
    cut_left: bool
    cut_right: bool
    signals: list[MissingSignal] = Field(max_length=32)


class Change(Contract):
    id: Alias
    offset_ms: int
    kind: Literal["SourceStateChanged", "SourceUnavailable", "FallbackSourceChanged",
                  "MetricSourceChanged", "SignificantChange", "ThrottleObserved", "SampleGap", "SamplingDelay"]
    metric: Metric | None = None
    device: Annotated[str, Field(pattern=r"^d[1-9][0-9]{0,2}$")] | None = None
    source: Source | None = None
    prev_source: Source | None = None
    gap: Gap | None = None


class Incident(Contract):
    id: Alias
    offset_ms: int
    category: Literal["UnexpectedShutdown", "BugCheck", "HardwareError", "DisplayDriver",
                      "Storage", "ApplicationCrash", "ApplicationHang", "WindowsErrorReporting", "Other"]
    severity: Literal["Information", "Warning", "Error", "Critical"]
    event_id: int = Field(ge=0, le=65535)


class Snapshot(Contract):
    version: Literal[1]
    demo: bool
    frames: int = Field(ge=0, le=21600)
    interval_ms: int = Field(ge=200, le=5000)
    selection: SelectedSignal | None = None
    query_status: Literal["Success", "Partial", "Unavailable", "PermissionDenied", "Error", "NotCaptured"]
    statistics: list[Statistic] = Field(max_length=128)
    changes: list[Change] = Field(max_length=20)
    incidents: list[Incident] = Field(max_length=20)

    @property
    def ids(self) -> set[str]:
        return {v.id for v in [*self.statistics, *self.changes, *self.incidents]}

    @model_validator(mode="after")
    def valid_ids(self):
        for prefix, rows in (("s", self.statistics), ("e", self.changes), ("i", self.incidents)):
            if any(row.id != f"{prefix}{index}" for index, row in enumerate(rows, 1)):
                raise ValueError("invalid evidence ordering")
        if any(s.samples > self.frames for s in self.statistics):
            raise ValueError("more observations than frames")
        focus = self.selection
        if focus:
            if (len(self.statistics) > 1 or self.frames == 0
                    or focus.before_first > self.frames - sum(s.samples for s in self.statistics)
                    or focus.anchor_ms is not None and focus.anchor_ms > focus.last_ms
                    or any((s.device, s.metric, s.unit) != (focus.device, focus.metric, focus.unit)
                           for s in self.statistics)
                    or any(not 0 <= e.offset_ms <= focus.last_ms for e in [*self.changes, *self.incidents])):
                raise ValueError("inconsistent selection")
            if focus.anchor_id and not any(e.id == focus.anchor_id and e.offset_ms == focus.anchor_ms
                                           for e in self.incidents):
                raise ValueError("invalid anchor")
            if focus.parts:
                parts = (focus.parts.before, focus.parts.at, focus.parts.after)
                if (focus.anchor_ms is None or sum(p.frames for p in parts) != self.frames
                        or sum(p.valid for p in parts) != sum(s.samples for s in self.statistics)):
                    raise ValueError("inconsistent breakdown")
        for e in self.changes:
            g = e.gap
            if g and (e.kind != "SampleGap" or g.frames > self.frames or g.last_ms < e.offset_ms
                      or g.resumed_ms is not None and (g.resumed_ms < g.last_ms or g.cut_right)
                      or g.level != "Capture" and (not g.signals or not e.device)):
                raise ValueError("inconsistent gap")
            if focus and (e.device not in (None, focus.device) or e.metric not in (None, focus.metric)
                          or g and (g.last_ms > focus.last_ms
                                    or g.resumed_ms is not None and g.resumed_ms > focus.last_ms
                                    or any((s.metric, s.unit) != (focus.metric, focus.unit) for s in g.signals))):
                raise ValueError("change outside selection")
        return self


class Finding(Contract):
    title: Text
    category: Literal["Thermal", "Performance", "Power", "Clock", "Memory", "Storage",
                      "Stability", "DataQuality", "Other"]
    assessment: Text
    explanation: Text
    evidenceIds: list[Alias] = Field(min_length=1, max_length=12)


class Analysis(Contract):
    summary: Text
    overallAssessment: Literal["Normal", "Attention", "PotentialIssue", "InsufficientData"]
    confidence: float = Field(ge=0, le=1)
    findings: list[Finding] = Field(max_length=12)
    recommendations: list[Text] = Field(max_length=12)
    uncertainties: list[Text] = Field(max_length=12)
    spokenSummary: str = Field(min_length=1, max_length=180)


class Status(Contract):
    id: str
    state: State
    trace_id: str
    error: str | None


class Result(Contract):
    id: str
    model: str
    repair_used: bool
    result: Analysis
