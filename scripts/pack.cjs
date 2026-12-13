#!/usr/bin/env node
// Packs every plugins/<id>/ into dist/<id>-<version>.vplugin and writes index.json, in the formats Vetro reads
// (app/docs/plugins.md in andrearicci93/vetro). Same rules as Vetro's own `vetro-plugin.cjs pack`:
// text files only, no dotfiles, node_modules or config.json, at most 20 files and 512 KB.
'use strict';
const fs = require('fs'), path = require('path'), crypto = require('crypto');
const root = path.join(__dirname, '..');
const ID_RE = /^[a-z][a-z0-9-]{1,31}$/, FILE_RE = /^[A-Za-z0-9._\/-]+$/, MAX_FILES = 20, MAX_BYTES = 512 * 1024;

function die(msg) { console.error('pack: ' + msg); process.exit(1); }

function pack(folder) {
    const manifest = JSON.parse(fs.readFileSync(path.join(folder, 'manifest.json'), 'utf8'));
    if (!ID_RE.test(manifest.id || '') || manifest.id !== path.basename(folder)) die(folder + ': id must match the folder and ' + ID_RE);
    if (manifest.apiVersion !== 1) die(manifest.id + ': apiVersion must be 1');
    if (!/^\d+\.\d+\.\d+$/.test(manifest.version || '')) die(manifest.id + ': version must look like 1.2.3');
    if ((manifest.name || '').length > 40 || (manifest.description || '').length > 160 || (manifest.author || '').length > 60) die(manifest.id + ': name/description/author too long');
    (manifest.permissions || []).forEach((p) => { if (p !== 'exec') die(manifest.id + ': unknown permission ' + p); });
    if (manifest.ui && !(manifest.ui.label && manifest.ui.label.length <= 24)) die(manifest.id + ': ui.label must be 1-24 characters');
    const files = {};
    (function walk(dir, prefix) {
        for (const n of fs.readdirSync(dir).sort()) {
            const full = path.join(dir, n), rel = prefix + n;
            if (n.charAt(0) === '.' || n === 'node_modules' || n === 'config.json') continue;
            if (fs.statSync(full).isDirectory()) { walk(full, rel + '/'); continue; }
            if (rel === 'manifest.json') continue;
            const buf = fs.readFileSync(full);
            if (buf.includes(0)) die(rel + ' is binary; a bundle holds text only');
            if (!FILE_RE.test(rel)) die(rel + ': file names may use a-z A-Z 0-9 . _ - /');
            files[rel] = buf.toString('utf8');
        }
    })(folder, '');
    const names = Object.keys(files), total = names.reduce((s, n) => s + Buffer.byteLength(files[n]), 0);
    if (!names.length || names.length > MAX_FILES) die(manifest.id + ': 1 to ' + MAX_FILES + ' files');
    if (total > MAX_BYTES) die(manifest.id + ': larger than 512 KB');
    if (typeof files[manifest.main || 'index.js'] !== 'string') die(manifest.id + ': entry file missing');
    const text = JSON.stringify({ format: 'vetro-plugin', version: 1, manifest, files }) + '\n';
    return { manifest, text, sha256: crypto.createHash('sha256').update(text).digest('hex') };
}

const ids = fs.readdirSync(path.join(root, 'plugins')).filter((n) => fs.statSync(path.join(root, 'plugins', n)).isDirectory()).sort();
fs.mkdirSync(path.join(root, 'dist'), { recursive: true });
const entries = ids.map((id) => {
    const r = pack(path.join(root, 'plugins', id)), m = r.manifest;
    const file = 'dist/' + m.id + '-' + m.version + '.vplugin';
    fs.writeFileSync(path.join(root, file), r.text);
    console.log(file + '  sha256 ' + r.sha256);
    return { id: m.id, name: m.name || m.id, version: m.version, author: m.author || '', description: m.description || '', permissions: m.permissions || [], url: file, sha256: r.sha256 };
});
fs.writeFileSync(path.join(root, 'index.json'), JSON.stringify({ format: 'vetro-plugin-index', version: 1, plugins: entries }, null, 2) + '\n');
console.log('index.json: ' + entries.length + ' Shard(s)');
