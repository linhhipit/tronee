import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { SessionApp } from './routing/SessionApp';
import './styles.css';

const root = document.getElementById('root');
if (!root) {
  throw new Error('Missing application root.');
}

createRoot(root).render(
  <StrictMode>
    <SessionApp />
  </StrictMode>,
);
