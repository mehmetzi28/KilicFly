// Bundles the tablet app into src/KilicFly.Core/Connector/KilicFly.js, which KilicFly embeds and installs.
// The result is committed, so building KilicFly itself needs no Node.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

const { version } = JSON.parse(readFileSync(new URL('package.json', import.meta.url), 'utf8'));

await build({
  entryPoints: [fileURLToPath(new URL('src/app.js', import.meta.url))],
  outfile: fileURLToPath(new URL('../src/KilicFly.Core/Connector/KilicFly.js', import.meta.url)),
  bundle: true,
  format: 'iife',
  target: 'es2017',
  charset: 'ascii',
  legalComments: 'none',
  define: { CONNECTOR_VERSION: JSON.stringify(version) },
  banner: { js: `/* KilicFly connector ${version}. Built from connector/, do not edit. Contains @microsoft/msfs-efb-api, MIT License, (c) Asobo Studio. */` },
  plugins: [{
    // The tablet already has the avionics framework loaded as a global. A second copy would not share its state.
    name: 'sim-globals',
    setup(b) {
      b.onResolve({ filter: /^@microsoft\/msfs-sdk$/ }, () => ({ path: 'msfssdk', namespace: 'sim-global' }));
      b.onLoad({ filter: /.*/, namespace: 'sim-global' }, () => ({ contents: 'module.exports = window.msfssdk;', loader: 'js' }));
    },
  }],
});
