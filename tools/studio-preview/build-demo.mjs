// 用法：node tools/studio-preview/build-demo.mjs [输出文件]
// 把 Web/studio.html 加工成可在普通浏览器里离线运行的预览页（注入假后端，看板预览换成静态示意）。
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
const here = dirname(fileURLToPath(import.meta.url));
const out = resolve(process.argv[2] ?? resolve(here, 'dist/studio-demo.html'));
let html = readFileSync(resolve(here, '../../Web/studio.html'), 'utf8');
const mock = readFileSync(resolve(here, 'mock-api.js'), 'utf8');
const board = readFileSync(resolve(here, 'board-placeholder.html'), 'utf8');
const before = html;
html = html.replace(/src:'\/\?preview='\+previewKind\+\(previewSubject\?'&subject='\+encodeURIComponent\(previewSubject\):''\)\+'&hb=0'/, 'srcdoc:window.__BOARD_HTML__');
if (html === before) throw new Error('未找到看板预览 iframe，请更新 build-demo.mjs');
html = html.replace("const TOKEN='__EXAM_TOKEN__';", "const TOKEN='demo';");
const inject = `<script>window.__BOARD_HTML__=${JSON.stringify(board).replace(/<\/script/gi, '<\\/script')};</script>\n<script>${mock.replace(/<\/script/gi, '<\\/script')}</script>\n`;
html = html.replace('<script>\nconst TOKEN', inject + '<script>\nconst TOKEN');
mkdirSync(dirname(out), { recursive: true });
writeFileSync(out, html);
console.log('已生成', out, (html.length / 1024).toFixed(0) + ' KB');
