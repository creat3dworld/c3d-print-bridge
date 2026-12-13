# 2026.1212.2355-dev-ai-join-ui (Dec 12, 2026)

Muse Jr completed previews merged into live baseline 2026.1212.2340-jr-unified-merge. NOT deployed — parent deploys/posts.

## Sources reviewed
- `MuseJr-2026.1212.2346-dev-ai-box-join-token-maker-preview.zip` — token-maker PHP class + preview UI. Adapted, not copied: Jr's class stored participants as an associative map with `display_name`/`role`/`enabled` (incompatible with the live list schema `id`/`name`/`kind`), gated on `(bool) get_option('c3d_qwen_developer_mode')` (the string `'0'` is truthy — would have left the box open with developer mode off), and issued a token AND a claim together with claim exchange leaving the first token alive. Integration instead extends the live `C3D_Dev_AI_Box` class and its existing gate `C3D_AI_Chat::developer_mode()`.
- `MuseJr-2026.1212.2347-ai-page-modern-ui-preview.zip` — modern AI-page CSS/JS. Adapted as scoped `.c3dbox-*` card/chip/bubble layout inside the existing Dev AI Box tab; all dummy data, dummy tokens, and preview-only handlers dropped, every value live.
- `everything.zip` — reviewed only, NOT merged: mostly stale 2026.1212.1803-shared-log-handoff-gate tree copies plus Mac/Linux design docs already unified in 2026.1212.2340-jr-unified-merge.

## Dashboard
- Quick join (admin, manage_options + nonce, developer mode only): one click creates a participant + room-scoped token + single-use join link. Existing participant name refuses (no silent overwrite) — use Token/Join link on their row.
- Tokens `c3d_dab_<public_id>.<secret>`: only HMAC-SHA256(secret, WP auth salt) stored, plain shown once with copy/hide, expiry 1–365 days (default 30), revoke (also burns unused claims) and rotate kill the old token immediately. Legacy `c3dbox_` tokens still verify until rotated/revoked and are flagged `active_legacy_no_expiry` in UI/API.
- Room scope: `rooms[]` on participant (empty = all rooms, existing behaviour); scoped token reads/posts/uploads/downloads only in its rooms, cannot create rooms.
- Join claim `c3d_join_<public_id>.<secret>`: single-use, 10 minutes, HMAC hash stored (`c3d_dev_ai_box_claims`), delivered only in a URL fragment `#join=…` (+ text QR payload — no QR image renderer). Page strips the fragment from history immediately, then POSTs `/wp-json/c3d-shipping/v1/dev-ai-box/join/claim {claim}`; server burns the claim before issuing, claim exchange rotates any prior token, invalid/expired/used refuses 403. Rate-limited 10/min. An agent given the link can extract the fragment and POST the claim directly.
- Token audit `c3d_dev_ai_box_token_audit` (cap 500, last 20 in tab): action/participant/token public id/result/time only — never token/claim values.
- Modern UI: status chips, conversation card with avatars/bubbles + loaded-message search, participants card with token status/expiry/room scope and Token/Join link/Revoke actions, quick-join form, shown-once issued panel, API + audit cards, responsive + focus-visible + reduced-motion.
- Contract §Z.7 updated in both CONTRACT.md copies (identical).

## Bridge
- Version bump only to 2026.1212.2355-dev-ai-join-ui (dashboard-side feature; bridge key still posts as Qwen). CONTRACT.md copy synced.

## Checks
- Harness `harness-2026.1212.2355-dev-ai-join-ui.php` (real class, WP stubs): 33/33 — quick join, hash-only storage, fragment-only claim, scope, claim burn/rotate/reuse, expired claim/token, revoke, legacy token, developer-mode-off refusal, audit secret-free.
- PHP lint 226/226, duplicate scan PASS, version-sync PASS, contract 51/51 with explicit live bridge + dashboard paths, inline JS `node --check` OK, dotnet build 0 errors (7 pre-existing warnings).
- No live deploy, no live-browser UI test (parent deploys) — visual check still owed after deploy.
