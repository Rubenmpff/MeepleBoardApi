// Inspect original PNG files exported by the app. Read-only; never follows a URL or prints metadata values.
// node tools/DeviceTestApi/verify-match-card-export.cjs /absolute/path/to/card.png [...]
if (require.main !== module) return;
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const root = path.resolve(__dirname, '../..'), bin = path.join(root, '.device-tests/bin/image-metadata');
const source = path.join(__dirname, 'image-metadata.swift');
const files = process.argv.slice(2);
assert.ok(files.length, 'Pass the original local PNG export(s), not screenshots or URLs.');
const table = Array.from({ length: 256 }, (_, n) => { let c = n; for (let i = 0; i < 8; i++) c = c & 1 ? 0xedb88320 ^ c >>> 1 : c >>> 1; return c >>> 0; });
const crc32 = data => { let c = 0xffffffff; for (const byte of data) c = table[(c ^ byte) & 255] ^ c >>> 8; return (c ^ 0xffffffff) >>> 0; };
if (!fs.existsSync(bin) || fs.statSync(bin).mtimeMs < fs.statSync(source).mtimeMs) {
  fs.mkdirSync(path.dirname(bin), { recursive: true });
  execFileSync('swiftc', ['-module-cache-path', path.join(root, '.device-tests/swift-module-cache'), source, '-o', bin], { stdio: 'pipe' });
}
for (const file of files) {
  assert.ok(path.isAbsolute(file) && fs.statSync(file).isFile(), 'Expected an absolute local file.');
  const b = fs.readFileSync(file);
  assert.equal(b.subarray(0, 8).toString('hex'), '89504e470d0a1a0a', 'Not a PNG file');
  let offset = 8, ended = false; const chunks = [];
  while (offset < b.length) {
    assert.ok(!ended && offset + 12 <= b.length, 'Unexpected data after IEND or truncated chunk');
    const length = b.readUInt32BE(offset), end = offset + 12 + length;
    assert.ok(end <= b.length, 'Truncated PNG');
    const type = b.toString('ascii', offset + 4, offset + 8);
    assert.equal(crc32(b.subarray(offset + 4, end - 4)), b.readUInt32BE(end - 4), 'Invalid PNG CRC');
    const renderingChunks = new Set(['IHDR', 'IDAT', 'IEND', 'PLTE', 'cHRM', 'gAMA', 'iCCP', 'sBIT', 'sRGB', 'bKGD', 'tRNS', 'pHYs', 'eXIf']);
    assert.ok(renderingChunks.has(type), 'Unexpected metadata or non-rendering chunk: ' + type);
    chunks.push(type); ended = type === 'IEND'; offset = end;
  }
  assert.ok(ended && chunks[0] === 'IHDR' && chunks.filter(c => c === 'IHDR').length === 1 && chunks.includes('IDAT'));
  assert.equal(b.readUInt32BE(16), 1080, 'Width must be exactly 1080 pixels');
  assert.equal(b.readUInt32BE(20), 1920, 'Height must be exactly 1920 pixels');
  const inspection = JSON.parse(execFileSync(bin, [file], { encoding: 'utf8' }).trim());
  assert.equal(inspection.decodes, true, 'ImageIO cannot decode the export');
  assert.equal(inspection.width, 1080); assert.equal(inspection.height, 1920); assert.equal(inspection.orientation, 1);
  for (const flag of ['gps', 'camera', 'artist', 'dates', 'iptc', 'pngText']) assert.equal(inspection[flag], false, 'Identifying metadata found: ' + flag);
  const allowed = new Set(['tiff:Orientation', 'exif:ColorSpace', 'exif:PixelXDimension', 'exif:PixelYDimension']);
  assert.ok(inspection.tags.every(tag => allowed.has(tag)), 'Unexpected metadata tag(s); inspect tag names before approving.');
  console.log(JSON.stringify({ file: path.basename(file), width: inspection.width, height: inspection.height, orientation: inspection.orientation,
    identifyingMetadata: false, chunks, tags: inspection.tags, decodes: true }));
}
