import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { siteIdentity } from "@thekrystalship/krystal/vite";
import identity from "./identity.js";

// The page is served by the front from a directory of its own (Front:PageDirectory), at the front's own address.
export default defineConfig({
  plugins: [react(), siteIdentity(identity)],
  // The design system is one chunk; the size warning would fire on every build.
  build: { outDir: "dist", target: "es2022", chunkSizeWarningLimit: 2500 },
});
