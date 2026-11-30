const grid=document.querySelector('#grid'),search=document.querySelector('#search'),suggestions=document.querySelector('#suggestions');
const summary=document.querySelector('#summary'),title=document.querySelector('#title'),crumbs=document.querySelector('#crumbs'),empty=document.querySelector('#empty');
let currentPath='',timer;
const esc=s=>String(s).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const size=n=>n==null?'文件夹':n<1024?n+' B':n<1048576?(n/1024).toFixed(1)+' KB':n<1073741824?(n/1048576).toFixed(1)+' MB':(n/1073741824).toFixed(2)+' GB';
const date=s=>new Date(s).toLocaleDateString('zh-CN');
async function get(url){const r=await fetch(url);if(!r.ok)throw Error();return r.json()}
function render(items){
  grid.innerHTML=items.map(x=>`<a class="item ${x.isDirectory?'folder':''}" href="${x.isDirectory?'#':'/api/download?path='+encodeURIComponent(x.path)}" ${x.isDirectory?`data-path="${esc(x.path)}"`:'download'}>
    <div class="icon">${x.isDirectory?'📁':'📦'}</div><div class="details"><div class="name" title="${esc(x.name)}">${esc(x.name)}</div><div class="meta">${size(x.size)} · ${date(x.modified)}</div></div><span class="download">${x.isDirectory?'›':'↓'}</span></a>`).join('');
  grid.querySelectorAll('.folder').forEach(a=>a.onclick=e=>{e.preventDefault();browse(a.dataset.path)});
  empty.hidden=items.length>0;summary.textContent=`共 ${items.length} 项`;
}
function drawCrumbs(){
  const parts=currentPath.split('/').filter(Boolean);let path='';
  crumbs.innerHTML=`<button data-path="">全部软件</button>`+parts.map(p=>{path+=(path?'/':'')+p;return ` <span> / </span> <button data-path="${esc(path)}">${esc(p)}</button>`}).join('');
  crumbs.querySelectorAll('button').forEach(b=>b.onclick=()=>browse(b.dataset.path));
}
async function browse(path=''){
  try{currentPath=path;search.value='';title.textContent=path?path.split('/').pop():'全部软件';summary.textContent='正在读取…';render((await get('/api/browse?path='+encodeURIComponent(path))).items);drawCrumbs()}
  catch{grid.innerHTML='';summary.textContent='无法读取软件目录，请检查服务器目录配置。';empty.hidden=false}
}
async function doSearch(){
  const q=search.value.trim();document.querySelector('#clear').hidden=!q;
  if(!q){suggestions.hidden=true;return browse(currentPath)}
  try{const items=await get('/api/search?q='+encodeURIComponent(q));title.textContent=`“${q}”的搜索结果`;render(items);suggestions.innerHTML=items.slice(0,7).map(x=>`<div class="suggestion" data-path="${esc(x.path)}" data-dir="${x.isDirectory}"><span>${x.isDirectory?'📁':'📦'} ${esc(x.name)}</span><small>${x.isDirectory?'文件夹':size(x.size)}</small></div>`).join('');suggestions.hidden=!items.length;suggestions.querySelectorAll('.suggestion').forEach(el=>el.onclick=()=>el.dataset.dir==='true'?browse(el.dataset.path):location.href='/api/download?path='+encodeURIComponent(el.dataset.path))}
  catch{summary.textContent='搜索服务暂时不可用'}
}
search.oninput=()=>{clearTimeout(timer);timer=setTimeout(doSearch,180)};
search.onkeydown=e=>{if(e.key==='Enter'){suggestions.hidden=true;doSearch()}};
document.querySelector('#clear').onclick=()=>{search.value='';browse(currentPath)};
document.querySelector('#refresh').onclick=()=>browse(currentPath);
document.addEventListener('click',e=>{if(!e.target.closest('.search-wrap'))suggestions.hidden=true});
browse();
