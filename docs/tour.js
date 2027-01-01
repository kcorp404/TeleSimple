const modal=document.querySelector('dialog');
document.querySelectorAll('.expand').forEach(link=>link.addEventListener('click',e=>{
 if(!modal.showModal||e.ctrlKey||e.metaKey||e.shiftKey)return;
 e.preventDefault();const img=modal.querySelector('img');img.src=link.href;img.alt=link.querySelector('img').alt;modal.showModal();
}));
modal.addEventListener('click',()=>modal.close());
const links=[...document.querySelectorAll('nav a')];
function sync(){let active=links.filter(a=>document.querySelector(a.hash).getBoundingClientRect().top<125).pop()||links[0];if(window.scrollY+innerHeight>=document.documentElement.scrollHeight-2)active=links.at(-1);links.forEach(a=>a.classList.toggle('active',a===active))}
addEventListener('scroll',sync,{passive:true});sync();