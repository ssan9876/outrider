import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

export default defineConfig({
  plugins: [react()],
  build: { outDir: "../src/Beacon.Server/wwwroot", emptyOutDir: true },
  server: { proxy: { "/api": { target: "https://localhost:8443", secure: false } } },
});
