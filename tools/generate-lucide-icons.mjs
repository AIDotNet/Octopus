import fs from 'fs'; import path from 'path';
const root=process.argv[2], out=process.argv[3];
const dir=path.join(root,'dist/esm/icons'); const lines=[]; let icons=0, aliases=0;
const esc=v=>String(v).replace(/&/g,'&amp;').replace(/"/g,'&quot;').replace(/</g,'&lt;');
for(const f of fs.readdirSync(dir).filter(f=>f.endsWith('.mjs')).sort()){
  const name=f.slice(0,-4); if(name==='index') continue; const src=fs.readFileSync(path.join(dir,f),'utf8');
  const al=src.match(/export \{ default \} from '\.\/([a-z0-9-]+)\.mjs'/);
  if(al){lines.push(`${name}\t=${al[1]}`);aliases++;continue;}
  const m=src.match(/const __iconData = (\{[\s\S]*?\n\});/); if(!m){console.error('skip',name);continue;}
  const d=new Function('return '+m[1])();
  lines.push(name+'\t'+d.node.map(([t,a])=>`<${t} ${Object.entries(a).filter(([k])=>k!=='key').map(([k,v])=>`${k}="${esc(v)}"`).join(' ')}/>`).join('')); icons++;
}
fs.writeFileSync(out,lines.join('\n')+'\n'); console.log(icons,aliases,fs.statSync(out).size);
