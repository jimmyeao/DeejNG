# DeejNG Windows releases

The Windows release workflow accepts new owner-pushed tags in the existing four-part format (for example, `v1.2.3.4`). Use a reviewed commit from `master`. The tag sets the application and ClickOnce versions. Keep the version above the deployed version.

Hosted Actions builds the framework-dependent x64 app and uploads `publish/` without debug symbols plus `installer/ClickOnce.proj`. The draft job uses the artifact ID to queue the release. It refuses to replace an existing draft or release. The artifact is unsigned and intended only for packaging.

## ClickOnce packaging order

1. The trusted signing host checks the workflow, artifact and recipe against the reviewed configuration. Changes to the workflow, recipe or publish file list need a matching local review.
2. The `Launcher` target generates the application-specific ClickOnce launcher. The signer timestamps and verifies `DeejNG.exe` and `Launcher.exe` before the `Package` target runs.
3. `Package` generates the application manifest, versioned `.deploy` files, deployment manifest and .NET 10 x64 web bootstrapper. It preserves the existing ClickOnce identity, foreground updates and manifest signing settings.
4. The signer timestamps and verifies `setup.exe`, checks both manifests against the staged files and adds only `setup.exe` to the draft.

## Publication hold

The web bootstrapper downloads the application from the existing ClickOnce feed. **Keep the release in draft** until feed deployment and verification are in place. Uploading the bootstrapper to GitHub alone would still install the version served by the feed.

An approved deployment must verify the signed payload and timestamps, stage and verify the versioned folder, and switch `DeejNG.application` last. Verify the live manifest chain, the bootstrapper download and an upgrade from the previous version before approving publication. Changing any deployed binary requires regenerating its manifest chain.
