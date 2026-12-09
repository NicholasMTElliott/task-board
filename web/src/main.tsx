import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import "@fontsource/atkinson-hyperlegible/400.css";
import "@fontsource/atkinson-hyperlegible/700.css";
import "./styles.css";
import { App } from "./App";
import { EvidenceViewerProvider } from "./EvidenceViewer";
import { LiveProvider } from "./live";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <LiveProvider>
      <EvidenceViewerProvider>
        <App />
      </EvidenceViewerProvider>
    </LiveProvider>
  </StrictMode>,
);
