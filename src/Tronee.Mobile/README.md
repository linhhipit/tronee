# Tronee Mobile

Expo SDK 58 Development Build for Android and iOS. The app opens a single
Foundation route in a typed native stack. The screen can check API liveness and
readiness when you configure an API origin.

## Setup and verification

Run the commands from `src/Tronee.Mobile` with Node.js 24.24.0 and npm 11.21.3.
With nvm, run `nvm install` and `nvm use` to select the version in `.nvmrc`.

```sh
npm ci
npm run lint
npm run format:check
npm run typecheck
npm test
npm run bundle:android
npm run bundle:ios
```

Use `npm run format` to apply Prettier. The Node tests use synthetic transports
and cover origin validation, HTTP outcomes, timeouts, and cancellation. The
Metro exports write Android and iOS JavaScript bundle artifacts to `dist/`.
Native compilation and runtime checks require the platform tools below.

## API configuration

Copy `.env.example` to `.env.local` and set `EXPO_PUBLIC_API_ORIGIN` to the
HTTPS origin of an approved Development or Testing API, such as
`https://api.example.test`. Use the origin alone, with an optional port or
trailing slash. Keep credentials and other secrets out of all
`EXPO_PUBLIC_*` values because Expo embeds them in the app bundle. Reload the app
after changing the value.

The screen is usable without an API origin. With a configured origin, pressing
**Check API health** sends anonymous GET requests to `/health/live` and
`/health/ready`. Each request has a five-second timeout. The app reports HTTP
200 as healthy and HTTP 503 as unavailable.

## Local Development Build

- Android requires a compatible JDK, Android SDK, and ADB, plus an authorized
  Android emulator or USB device. Run `npm run android` to compile and install
  the debug build.
- iOS requires macOS with Xcode, CocoaPods, and an iOS Simulator. Run
  `npm run ios` to compile and install the debug build. A physical device also
  requires an authorized signing setup.
- Run `npm start` and open the installed Development Build. Metro listens on
  localhost by default. For an Android USB device use
  `adb reverse tcp:8081 tcp:8081`. A physical iOS device requires an approved
  network path to Metro. Stop Metro with Ctrl+C.
- Expo generates the native projects locally. After changing a native
  dependency or the Expo app configuration, regenerate and rebuild on the
  appropriate host after preserving any local native changes.

On each platform, launch the build and verify that the text and button remain
usable with larger system text. Enable TalkBack or VoiceOver and check the
heading, button and its busy state, and the two health results. Verify the
unconfigured and configured states using an authorized API or fixture.

See [Expo's local Development Build guide](https://docs.expo.dev/guides/local-app-development/).
