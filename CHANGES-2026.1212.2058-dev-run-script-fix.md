# 2026.1212.2058-dev-run-script-fix
Fix for 2026.1212.2045-dev-run-script critical error / rollback: C3D_Admin::menu_sections_with_dev() called itself instead of menu_sections() — infinite recursion on every admin page render. One-line fix; dev-run-script feature otherwise unchanged. Bridge version bump only.
Checks: harness 70/70, recursion regression PASS, PHP lint clean, version-sync PASS, contract 51/51, dotnet 0 errors.
