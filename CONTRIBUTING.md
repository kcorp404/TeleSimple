# Contributing to TeleSimple

## Reproduce a problem

Use fictional data and an isolated test profile. Specify the platform, preview version and service. Distinguish offline UI checks from signed-in tests. No live account is needed to report a layout problem.

Keep messages, logs, login codes, API credentials, phone numbers, QR codes or session files out of public reports. For a sensitive issue, use private vulnerability reporting if enabled. Never post sensitive details in an issue.

## A first contribution

Check the light and dark layouts with long fictional names at 125% and 150% scaling. Include the smallest reproducing window size and a regression check for any layout fix.

## Check a patch

On Windows, follow [Build from source](README.md#build-from-source) and run `dotnet test tests/TeleSimple.Tests/TeleSimple.Tests.csproj -c Release`. For the Rust bridge run `cargo test --locked` from native/wa-bridge. See [Mac](docs/MACOS.md) and [Linux](linux/README.md) for platform checks.

Keep each pull request focused. Describe the change, affected platforms, tests you ran and anything you could not verify. For UI changes, include before and after views using fictional data. If you used an AI assistant, review every change and explain how you verified the result.

For website work, run `python -m http.server 8000 --directory docs` and open http://localhost:8000/. Check narrow and desktop widths, keyboard navigation and all changed links.
