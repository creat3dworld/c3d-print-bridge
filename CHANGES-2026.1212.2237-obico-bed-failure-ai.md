# 2026.1212.2237-obico-bed-failure-ai
Obico-style local per-frame detector (concepts only, no AGPL code/weights). No screenshot/baseline comparison.
- LocalDetector: CPU per-frame bed occupancy/edge classification; clear/object/spaghetti confident verdicts stand alone, uncertain falls back to Qwen vision (qwen2.5vl).
- Bed recheck: detector first so VRAM-full Qwen4 cannot stall rechecks; two-frame clear; cleared bed re-runs dispatch same tick (shift jobs when clear).
- Failure: PerFrameFailureDetector replaces baseline FailureDetector in FailureWatch; Qwen vision fallback for detached/blob/shift/air-printing, two agreeing frames confirm. Auto-pause gate unchanged.
Honest: heuristic detector, no trained weights; not live-proven on real camera frames.
