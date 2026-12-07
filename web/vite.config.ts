import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Dev: API runs on 127.0.0.1:5080 (Development + CloudflareAccess:DevUser). Build goes into the API's wwwroot.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    host: "127.0.0.1",
    proxy: { "/api": "http://127.0.0.1:5080", "/healthz": "http://127.0.0.1:5080" },
  },
  build: { outDir: "../lambda/src/TaskBoard.Api/wwwroot", emptyOutDir: true },
});
