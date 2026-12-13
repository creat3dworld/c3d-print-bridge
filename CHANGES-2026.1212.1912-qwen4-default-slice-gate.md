# 2026.1212.1912-qwen4-default-slice-gate
- AI model: default qwen4 (qwen4-35b-a3b-q3:latest > qwen4:latest > any qwen4* > qwen3:32b); exact-'qwen4' check missed reported tags. Per-user selection persists (user meta, save on change + on send, health selected_model, stale pick falls back to qwen4).
- Slice gate: IsSlicing = slicer process alive only; service stale slicing record with free gate ignored; update gate live re-probes instead of stale tick snapshot; stale update-state.json (>15m, supervisor disabled/dead) no longer blocks legacy install forever.
Checks: harness 6/6, PHP lint 224, JS ok, version-sync PASS, contract 50/50, dotnet 0 errors. Not deployed.
