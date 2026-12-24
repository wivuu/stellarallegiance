## Project delegation

In an Astra session, own requirements, architecture, planning, complex debugging, orchestration, review and the final answer. By default use the native `delegate` tool for routine work. Pass `role` and `task`:

- `scout`: locate relevant code and tests; report paths and line numbers.
- `coder`: implement the agreed change and write tests within the specified scope.
- `validator`: run checks and summarize failures without modifying source.

Use the appropriate role, not necessarily all three. Each call starts a fresh local Qwen session in the same checkout, without chat history. Give it a self-contained task with relevant decisions, permitted paths, constraints and acceptance checks. Allow enough time for local inference. Check git status before handing off; preserve existing edits. Run workers sequentially and do not edit concurrently.

Review the actual diff and new files yourself, not just the report. Check validation evidence. After two unsuccessful attempts at the same task, stop delegating it and diagnose. If the worker is unavailable, say so and ask before substituting Astra for routine work. Never silently switch providers.

Honor Astra-only requests by skipping workers. For Qwen-only work, select Qwen Flash Next via `/model`; if still on Astra, explain how to switch before proceeding. On Qwen or another manually selected model, do the work directly without delegation.
