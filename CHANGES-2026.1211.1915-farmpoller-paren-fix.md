# 2026.1211.1915-farmpoller-paren-fix

Fix CS1026 build failure in FarmPoller.cs lines 1360, 1498, 1528: each LiveIp waiting-job predicate was missing one closing parenthesis. No behaviour change beyond making 2026.1211.1716-colour-autofix-checklist compile.
Also removed duplicate BedVisualState/Confidence/Reason/Model definitions in Models.cs PrinterStatus (CS0102, kept the block with BedVisualUnix) exposed once CS1026 was fixed. Verified: dotnet build Release succeeded, 0 errors.
