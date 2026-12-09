import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import "@fontsource/atkinson-hyperlegible/400.css";
import "@fontsource/atkinson-hyperlegible/700.css";
import "./styles.css";
import { App } from "./App";
import { EvidenceViewerProvider } from "./EvidenceViewer";

// The live stream is per project, so App opens it and provides it (LiveScope).
createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <EvidenceViewerProvider>
      <App />
    </EvidenceViewerProvider>
  </StrictMode>,
);
