# Contributing

Corrections and new topics are welcome. An issue with a failing test is the most useful report.

A new topic needs:

1. A `Broken_` test that passes because the telemetry is wrong.
2. A `Fixed_by_` test for the same scenario.
3. A short section in `docs/` that says what the fix does **not** cover, with a link to official
   documentation.

Please assert counts, IDs and relationships, not timings. Use made-up data only.

Before you open a pull request:

```bash
dotnet build
dotnet test
```

The build treats warnings as errors. The tests need Docker. They run one at a time because activity
sources are shared by the whole process.
