import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import './index.css';
import { restore } from './lib/appearance';

// Restore the mode, theme, accent and density before first paint so there is no flash of the wrong ones.
restore();

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
