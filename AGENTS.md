# AGENTS.md

## Builds

GitHub Actions builds the Android APK. Do not run a local build to get one.

- The `build` workflow uploads the artifact `rigatools-apk`. The `release` workflow attaches the same APK to the draft release.
- For local work, download that artifact and install it with `adb install`. Do not run `./gradlew`.
- Run `./gradlew` in `android/` only when a device test genuinely needs a local build.
- If a local build is unavoidable, finish with `./gradlew --stop` in `android/`, so no Gradle daemon and no Kotlin daemon stays running.
