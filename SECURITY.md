# Security reporting

Do not include tokens, conversations, complete settings files or unredacted local paths in public issues.

Use [GitHub private vulnerability reporting](https://github.com/PascalePaF/codex-dream-skin/security/advisories/new) when enabled. Otherwise open an issue stating only the version and general impact, and ask for a private channel before sharing sensitive details.

The maintained custom product is the Windows manager and installer, starting at V1.0.0.A8 in this repository. Legacy upstream installation scripts remain for source history and are not used by the custom Setup.

The manager uses an independent wallpaper layer and whole-window transparency. It does not patch official binaries. Recovery and installation must verify process/path identity, reject redirected paths, preserve user data, and stop safely when identity cannot be verified.
