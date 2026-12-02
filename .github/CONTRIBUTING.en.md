# Contributing

Read README.en.md, NOTICE.md and docs/build-windows.md first. Reports should include product and Windows versions, media type, reproduction steps and expected/actual behavior. Redact private data; do not upload complete settings or libraries.

Preserve explicit Apply, ordinary official-client startup, user data and window restoration. Run relevant regressions, manager self-tests and installer tests in private fixtures. Prefer offscreen UI tests; do not automate the user's official client. Installation changes require rollback, redirection and unowned-file preservation coverage.

Use English commit messages. Keep root VERSION and CUSTOM_CHANGELOG.md aligned. The upstream engine version is separate. Never commit caches, secrets, private data or TASK_PROGRESS.md.
