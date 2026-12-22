# Tronee Web

Use Node.js 24.24.0 and npm 11.21.3. From this directory, run `npm ci` to restore the lockfile and `npm run dev` to start Vite. Open the local URL printed by Vite and use Ctrl+C to stop the server.

```sh
npm run lint
npm run format:check
npm run typecheck
npm test
npm run build
npm run preview
```

`npm test` runs synthetic HTTP client fixtures in Node.js. `npm run build` produces the static site in `dist/`. `npm run preview` serves that build locally. A deployed static host should serve `index.html` for browser routes and proxy `GET /health/live` and every `/api` path to the API on the same origin.

The welcome screen starts independently. The **Kiểm tra kết nối** button requests `GET /health/live`. For local development or preview, copy `.env.example` to `.env.local` and set `TRONEE_API_PROXY_TARGET` to the origin of an authorized local API or fixture. Vite reads the setting on startup and uses it server-side to proxy `/health/live` and every `/api` path. An HTTP 200 response with `Content-Type: application/json` and `{"status":"healthy"}` indicates that the API process responded.
