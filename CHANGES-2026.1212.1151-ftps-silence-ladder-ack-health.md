# 2026.1212.1151-ftps-silence-ladder-ack-health (Dec 12, 2026)

Live 11:48 EST: X2D FTPS 421 upload_failed Revolution 8x collar 3x,
drop reset 11:39 no ack visible, printing 0; P2S clear_error 134x
to stale 10.0.0.125 (live .127); health 100/100 despite error+
failures; U1 idle no job.

Diagnosis:
- Ladder pending escalation was in-memory: step 3 bridge restart
  killed it, step 4 printer reboot could never fire; ack state lost.
- Ack single-keyed by stale name; card lookup by name/ip missed.
- Probing FTPS every 60-120s may keep 421 session alive.
- Health telemetry whitelist omitted health/ftps/reset fields, so
  card defaulted 100/0; state ignored in score.
- P2S name/stored_ip stale .125 keyed clear/ack/health.
- Auto-shift only AMS holds, AMS-confirmed jobs never shifted.

Fix:
- Ladder state+pending persisted (reset-ladder-state.json), resumes
  after restart to step 4 reboot idle/error only, ack each step
  per-printer at live IP; dashboard ack under name+live-ip+serial.
- FTPS 421 = 10-min full silence, no connect at all, countdown
  ftps_silence_until_unix, single probe after, re-421 re-arms.
  Bambu MQTT system/reboot unproven X2D/P2S — named, silence fallback.
- Health caps: error <=40, offline <=20, failures/silence cap;
  telemetry whitelist carries health/ftps/reset fields.
- Live IP purges stale stored_ip/IP-as-name (P2S .127 everywhere).
- FTPS-blocked assigned printer = shift-eligible; candidate
  material/colour+slice gates unchanged, reslice queued, exact
  no-candidate reasons (e.g. U1 lacks PETG Black).

Checks: harness 19/19, dotnet 0 errors, PHP lint 223 clean,
contract 50/50, version-sync PASS. Package only, not deployed.
