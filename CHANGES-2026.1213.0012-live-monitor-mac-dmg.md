# 2026.1213.0012-live-monitor-mac-dmg

Merged Jr live monitor + Mac DMG onto 2026.1212.2355-dev-ai-join-ui. Parent deploys.

- Live monitor (Jr 2026.1213.0008-dev-ai-box-live-monitor-preview adapted, proposal PHP not copied): REST `GET /wp-json/c3d-shipping/v1/dev-ai-box/events?since_id=&room=` cursor feed (dev-mode + participant/bridge auth, room scope), secret-free `c3d_dev_ai_box_message_created` hook on message/file create, adaptive UI polling 10s active / 60s hidden, immediate poll on focus/online, desktop Notification opt-in button, unread title badge, dedupe by message id. SSE itself not shipped (shared-hosting timeout risk) — events feed is the bridge point.
- Mac DMG (Jr 2026.1213.0008-mac-dmg-installer-preview / repair): full dmg-layout (.app, Install/Remove Old Versions/Repair .command), build-dmg hdiutil script, install + remove-old-versions + repair scripts bundled in `bridge-client-setup/mac-dmg/`, renamed to 2026.1213.0012-live-monitor-mac-dmg. Installer removes old versions after installing new. Real .dmg must be built on a Mac (hdiutil) — not produced here.
- Bridge: version bump to 2026.1213.0012-live-monitor-mac-dmg + Mac DMG scripts.
