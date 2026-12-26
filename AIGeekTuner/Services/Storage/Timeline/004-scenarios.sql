-- 用户自填的场景只用于本机筛选与对比。与录制内容、模型输入及导出分开存放。
CREATE TABLE scenarios (
    sid INTEGER PRIMARY KEY REFERENCES sessions ON DELETE CASCADE,
    label TEXT NOT NULL CHECK(length(label) BETWEEN 1 AND 48)
) STRICT;
