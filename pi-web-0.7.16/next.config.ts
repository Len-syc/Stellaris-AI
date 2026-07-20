import type { NextConfig } from "next";
import { readFileSync } from "fs";
import { join } from "path";

const { version } = JSON.parse(readFileSync(join(__dirname, "package.json"), "utf8")) as { version: string };
let piVersion = "unknown";
try {
  const piPkgPath = join(__dirname, "node_modules/@earendil-works/pi-coding-agent/package.json");
  piVersion = (JSON.parse(readFileSync(piPkgPath, "utf8")) as { version: string }).version;
} catch { /* package not found, use default */ }

const nextConfig: NextConfig = {
  output: "standalone",
  experimental: {
    // Keep Windows release builds within modest commit limits. This affects
    // build-time page-data workers only, not the standalone server runtime.
    cpus: 2,
  },
  serverExternalPackages: [
    "@earendil-works/pi-coding-agent",
    "@earendil-works/pi-ai",
    "@earendil-works/pi-tui",
  ],
  // pi-coding-agent resolves these assets dynamically with fs at runtime, so
  // Next's static file tracer cannot discover them from the import graph.
  outputFileTracingIncludes: {
    "/api/**/*": [
      "./node_modules/@earendil-works/pi-coding-agent/dist/core/export-html/template.css",
      "./node_modules/@earendil-works/pi-coding-agent/dist/core/export-html/template.html",
      "./node_modules/@earendil-works/pi-coding-agent/dist/core/export-html/template.js",
      "./node_modules/@earendil-works/pi-coding-agent/dist/core/export-html/vendor/*.js",
      "./node_modules/@earendil-works/pi-coding-agent/dist/modes/interactive/assets/*",
      "./node_modules/@earendil-works/pi-coding-agent/dist/modes/interactive/theme/*.json",
    ],
  },
  async headers() {
    return [
      {
        source: "/",
        headers: [
          { key: "Cache-Control", value: "private, no-cache, max-age=0, must-revalidate" },
        ],
      },
    ];
  },
  env: {
    NEXT_PUBLIC_APP_VERSION: version,
    NEXT_PUBLIC_PI_VERSION: piVersion,
  },
};

export default nextConfig;
