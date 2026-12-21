# Tronee Mobile

Expo SDK 58 Development Build cho Android và iOS. Ứng dụng mở màn Tài khoản
và nhận liên kết trong lúc chạy. Người dùng đăng nhập khi mở tiến trình mới.
Phiên đang dùng được làm mới khi ứng dụng quay lại từ nền.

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

Đặt thêm `EXPO_PUBLIC_WEB_ORIGIN` là HTTPS origin của Web được duyệt để nhận
`/thong-bao` và `/hop-dong/<id>`. Scheme phát triển hiện nhận
`tronee-dev://contracts/<id>`. Liên kết xác minh email mở trong trình duyệt.
App giữ đích điều hướng tối đa 30 phút qua lần đăng nhập hoặc đổi tài khoản.

Trung tâm thông báo dùng API T10 đã tích hợp tại `/api/notifications`.
Luồng mở hợp đồng cần tích hợp bộ đọc bản
ghi hợp đồng có kiểm quyền theo tài khoản. Trước khi có bộ đọc đó, ứng dụng
báo đích chưa khả dụng và giữ trạng thái chưa đọc của thông báo.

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

Trên từng nền tảng, kiểm tra đăng nhập, xác minh qua Web, chuyển không gian làm
việc, mở liên kết khi app đang chạy và khởi động bằng liên kết. Thử đăng xuất
khi mất kết nối rồi khởi động lại. Kiểm tra cỡ chữ hệ thống lớn, bàn phím và
thông báo trạng thái với TalkBack hoặc VoiceOver bằng tài khoản tổng hợp.

See [Expo's local Development Build guide](https://docs.expo.dev/guides/local-app-development/).
