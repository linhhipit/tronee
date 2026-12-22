import react from '@vitejs/plugin-react';
import { defineConfig, loadEnv } from 'vite';

export default defineConfig(({ command, mode }) => {
  if (command === 'build') {
    return { plugins: [react()] };
  }

  const { TRONEE_API_PROXY_TARGET: target } = loadEnv(
    mode,
    process.cwd(),
    'TRONEE_',
  );
  if (!target) {
    return { plugins: [react()] };
  }

  const url = URL.parse(target);
  if (
    !url ||
    !['http:', 'https:'].includes(url.protocol) ||
    url.username ||
    url.password ||
    url.pathname !== '/' ||
    url.search ||
    url.hash
  ) {
    throw new Error('TRONEE_API_PROXY_TARGET must be an HTTP or HTTPS origin.');
  }

  const proxy = {
    '^/health/live(?:\\?|$)': { target: url.origin },
    '^/api(?:[/?]|$)': { target: url.origin },
  };
  return { plugins: [react()], server: { proxy }, preview: { proxy } };
});
