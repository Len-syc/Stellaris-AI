(() => {
  const css=document.createElement('style');css.textContent=`
    .operations-drawer .drawer-body .sec{padding-top:12px!important}.operations-drawer .sec-head{margin-bottom:15px}.operations-drawer .sec-head p{display:none}.operations-drawer .bottom{grid-template-columns:minmax(0,1.25fr) minmax(270px,.8fr)!important;gap:14px;margin-top:14px}.operations-drawer .bottom .council{grid-column:auto;padding:0 14px 14px}.operations-drawer .bottom .log{grid-column:auto;padding:0 14px 14px}.resource-trend{position:relative;overflow:visible;border:1px solid #304968;border-radius:10px;padding:18px 18px 15px;background:linear-gradient(145deg,#141f32 0%,#101827 62%,#0e1624 100%);box-shadow:inset 0 1px #ffffff09}.resource-trend:before{content:"";position:absolute;inset:0;pointer-events:none;border-radius:inherit;background:radial-gradient(ellipse at 50% -80%,#4b75ad25,transparent 55%)}.resource-trend-head{position:relative;z-index:3;display:flex;align-items:center;gap:15px;min-height:31px}.resource-trend-title{font-size:20px;font-weight:650;letter-spacing:-.035em}.resource-trend-title span{color:#83b8ff;margin-right:8px}.resource-trend-title small{font:10px var(--n);letter-spacing:.08em;color:#91a6c2;margin-left:8px}.trend-tools{margin-left:auto;display:flex;align-items:center;gap:10px}.resource-picker{position:relative;font:11px var(--x)}.resource-picker summary{list-style:none;cursor:pointer;user-select:none;border:1px solid #42658e;border-radius:5px;background:#152640;color:#dbeaff;padding:7px 10px;transition:border-color .16s,background .16s}.resource-picker summary::-webkit-details-marker{display:none}.resource-picker summary:hover,.resource-picker[open] summary{border-color:#79b9ff;background:#193153}.resource-picker summary span{color:#8fc2ff;margin-left:7px}.picker-menu{position:absolute;right:0;top:calc(100% + 7px);z-index:10;width:196px;padding:7px;border:1px solid #42648d;border-radius:7px;background:#0d1728;box-shadow:0 16px 36px #0009}.picker-menu p{margin:3px 6px 7px;color:#8499b8;font:9px var(--n);letter-spacing:.09em}.picker-option{display:flex;align-items:center;gap:7px;padding:7px 6px;border-radius:4px;color:#c4d2e4;cursor:pointer}.picker-option:hover{background:#162842}.picker-option input{accent-color:#68adff}.picker-dot{width:8px;height:8px;border-radius:50%;flex:none}.resource-legend{position:relative;z-index:2;display:flex;justify-content:flex-end;gap:14px;flex-wrap:wrap;margin:8px 1px 1px;color:#9aacC5;font-size:11px}.legend-item{display:flex;align-items:center;gap:5px}.legend-item i{width:9px;height:9px;border-radius:50%}.resource-plot{position:relative;z-index:1;display:block;width:100%;height:auto;min-height:290px;margin-top:1px;overflow:visible}.resource-plot .grid{stroke:#30445f;stroke-width:1}.resource-plot .axis-label{fill:#7188a8;font:13px var(--n)}.resource-plot .month-label{fill:#83a1c2;font:12px var(--n)}.resource-plot .zero-line{stroke:#a34d5d;stroke-width:1;stroke-dasharray:6 6;opacity:.8}.resource-plot .series-line{fill:none;stroke-width:4;stroke-linecap:round;stroke-linejoin:round}.resource-plot .point{stroke:#101827;stroke-width:3}.resource-summary{position:relative;z-index:2;display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:10px;margin-top:4px}.resource-stat{min-height:94px;padding:13px 14px;border:1px solid #2d4565;border-radius:7px;background:#121c2d}.resource-stat .stat-name{color:#9eb4d2;font-size:12px}.resource-stat strong{display:block;margin-top:6px;font:700 27px var(--n);letter-spacing:-.06em}.resource-stat .stat-change{display:block;margin-top:4px;font:11px var(--x);color:#8fa4c3}.resource-stat .stat-change.positive{color:#78e4b9}.resource-stat .stat-change.negative{color:#ff918a}.resource-stat .stat-change.watch{color:#ffcf77}.operations-drawer .bottom .panel{min-height:250px}@media(max-width:920px){.operations-drawer .bottom{grid-template-columns:1fr!important}.resource-summary{grid-template-columns:repeat(2,minmax(0,1fr))}.resource-trend{padding:15px}.resource-plot{min-height:240px}.resource-trend-title{font-size:18px}}@media(max-width:580px){.resource-trend-head{align-items:flex-start;flex-wrap:wrap}.trend-tools{margin-left:0}.resource-legend{justify-content:flex-start;gap:9px;margin-top:10px}.resource-plot{min-height:205px}.resource-summary{grid-template-columns:1fr 1fr}.resource-stat{min-height:82px;padding:10px}.resource-stat strong{font-size:23px}.resource-trend-title small{display:none}}
  `;document.head.append(css);
  const compactCss=document.createElement('style');compactCss.textContent=`
    .operations-drawer .bottom{margin-top:0!important}.resource-trend{margin-top:14px;padding:13px 15px 12px}.resource-trend-head{min-height:27px}.resource-trend-title{font-size:17px}.resource-trend-title span{margin-right:6px}.resource-trend-title small{font-size:9px;margin-left:7px}.resource-picker{font-size:10px}.resource-picker summary{padding:6px 9px}.resource-legend{gap:12px;margin:6px 1px 0;font-size:10px}.legend-item i{width:8px;height:8px}.resource-plot{min-height:0!important}.resource-plot .axis-label{font-size:12px}.resource-plot .month-label{font-size:11px}.resource-summary{gap:8px;margin-top:1px}.resource-stat{min-height:72px;padding:9px 11px}.resource-stat .stat-name{font-size:11px}.resource-stat strong{margin-top:4px;font-size:22px}.resource-stat .stat-change{margin-top:2px;font-size:10px}@media(max-width:920px){.resource-trend{padding:13px}.resource-trend-title{font-size:16px}}@media(max-width:580px){.resource-summary{grid-template-columns:1fr 1fr}.resource-stat{min-height:70px;padding:9px}.resource-stat strong{font-size:21px}}
  `;document.head.append(compactCss);
  const ops=document.querySelector('.operations-drawer .drawer-body .sec');
  if(!ops)return;
  const bottom=ops.querySelector('.bottom');
  bottom?.querySelector('.supply')?.remove();
  ops.querySelector('.trends')?.remove();
  const old=ops.querySelector('.resource-trend');if(old)old.remove();
  const panel=document.createElement('section');panel.className='resource-trend';
  panel.innerHTML=`<div class="resource-trend-head"><div class="resource-trend-title"><span>📈</span>资源月度结余 <small>近 12 个月</small></div><div class="trend-tools"><details class="resource-picker"><summary>＋ 显示资源 <span>⌄</span></summary><div class="picker-menu"><p>选择资源</p></div></details></div></div><div class="resource-legend" aria-label="当前显示资源"></div><svg class="resource-plot" viewBox="0 0 1000 260" role="img" aria-label="近十二个月资源月度结余"></svg><div class="resource-summary" aria-live="polite"></div>`;
  if(bottom)bottom.after(panel);else ops.append(panel);
  const series={
    energy:{label:'能量币',color:'#ffd21a',values:[118,120,125,128,130,132,135,138,140,142,144,142],change:'-2 较上月',tone:'negative'},
    minerals:{label:'矿物',color:'#c7cbd1',values:[95,94,93,92,91,90,90,89,89,89,88,89],change:'+1 较上月',tone:'positive'},
    alloys:{label:'合金',color:'#ff6f72',values:[8,6,4,2,0,-3,-6,-8,-10,-12,-14,-12],change:'+2 较上月',tone:'positive'},
    goods:{label:'消费品',color:'#4b9eff',values:[28,29,30,31,32,33,33,34,34,34,35,34],change:'-1 较上月',tone:'negative'},
    gas:{label:'稀有气体',color:'#bd8cff',values:[15,15,14,16,15,14,16,17,16,15,15,16],change:'+1 较上月',tone:'positive'},
    motes:{label:'易爆微粒',color:'#ff9e54',values:[12,11,10,9,8,7,5,4,3,2,1,0],change:'-1 较上月',tone:'negative'}
  };
  const visible=new Set(['energy','minerals','alloys','goods']);
  const menu=panel.querySelector('.picker-menu');
  const legend=panel.querySelector('.resource-legend');
  const svg=panel.querySelector('.resource-plot');
  const summary=panel.querySelector('.resource-summary');
  const NS='http://www.w3.org/2000/svg',months=['09','10','11','12','01','02','03','04','05','06','07','08'];
  function node(tag,attrs={},text=''){const el=document.createElementNS(NS,tag);Object.entries(attrs).forEach(([k,v])=>el.setAttribute(k,v));el.textContent=text;return el}
  function update(){
    legend.innerHTML='';summary.innerHTML='';svg.innerHTML='';
    const left=58,right=24,top=25,bottomY=205,w=1000-left-right,h=bottomY-top,min=-30,max=160;
    [160,122,84,46,8,-30].forEach(value=>{const y=top+(max-value)/(max-min)*h;svg.append(node('line',{x1:left,y1:y,x2:1000-right,y2:y,class:'grid'}));svg.append(node('text',{x:18,y:y+5,class:'axis-label'},String(value)));});
    const zero=top+(max)/(max-min)*h;svg.append(node('line',{x1:left,y1:zero,x2:1000-right,y2:zero,class:'zero-line'}));
    months.forEach((month,i)=>{const x=left+i*w/(months.length-1);svg.append(node('text',{x,y:240,'text-anchor':'middle',class:'month-label'},month));});
    [...visible].forEach(key=>{const item=series[key];const points=item.values.map((value,i)=>{const x=left+i*w/(months.length-1),y=top+(max-value)/(max-min)*h;return [x,y]});const line=node('polyline',{points:points.map(p=>p.join(',')).join(' '),stroke:item.color,class:'series-line'});line.append(node('title',{},`${item.label}：${item.values.at(-1)}`));svg.append(line);points.forEach(([cx,cy])=>svg.append(node('circle',{cx,cy,r:5,fill:item.color,class:'point'})));const li=document.createElement('span');li.className='legend-item';li.innerHTML=`<i style="background:${item.color}"></i>${item.label}`;legend.append(li);const stat=document.createElement('article');stat.className='resource-stat';const value=item.values.at(-1);stat.innerHTML=`<span class="stat-name">${item.label}</span><strong style="color:${item.color}">${value>0?'+':''}${value}</strong><span class="stat-change ${item.tone}">${item.change}</span>`;summary.append(stat);});
  }
  Object.entries(series).forEach(([key,item])=>{const label=document.createElement('label');label.className='picker-option';label.innerHTML=`<input type="checkbox" ${visible.has(key)?'checked':''} value="${key}"><i class="picker-dot" style="background:${item.color}"></i>${item.label}`;label.querySelector('input').addEventListener('change',event=>{if(!event.target.checked&&visible.size===1){event.target.checked=true;return;}event.target.checked?visible.add(key):visible.delete(key);update();});menu.append(label);});
  update();
})();

// 本地化静态骨架：动态模块创建完成后，统一其余仪表盘用语。
(() => {
  const text=(selector,value)=>{const el=document.querySelector(selector);if(el)el.textContent=value;};
  const html=(selector,value)=>{const el=document.querySelector(selector);if(el)el.innerHTML=value;};
  const each=(selector,values)=>document.querySelectorAll(selector).forEach((el,index)=>{if(values[index]!==undefined)el.textContent=values[index];});

  document.title='ORBITAL / 帝国指挥中枢';
  html('.brand','ORBITAL / AURELIA<small>帝国指挥网络</small>');
  html('.head-data','<div><b class="live">● 实时态势</b>存档日期 2387.06.17</div><div><b>情报更新</b>02:14:08 前</div><div><b>时间流速</b>II · 正常</div>');
  text('.head-btn','⌕ 搜索');
  text('.intro h1','帝国指挥中枢');
  text('.intro p','关键威胁与战略变动一览。');
  html('.cycle','当前周期<b>2387 · 06 · 17</b>');
  html('.alert','<b>▲ 优先处置</b><span>舰坞补给链已逼近临界；预计 23 个月后将施加舰队维护惩罚。</span><button onclick="brief.showModal()">查看处置简报 →</button>');

  html('.health .pt','帝国运作指数 <b>+4 / 上次存档</b>');
  text('.health .dial strong','整体稳定 · 边防承压');
  text('.health .dial small','经济盈余掩盖了边境防务缺口');
  each('.health .signal .line span',['殖民地稳定度','战略资源保障','凝聚力','危机应对']);
  each('.health .signal .line b',['良好 · 78','警戒 · 63','稳定 · 71','危险 · 42']);

  html('.map .pt','星域态势投影 <b>实时星域图</b>');
  const mapLabels=['AURELIA','新上海','锻炉星','曙光港','深空边境','未勘探星域'];
  each('.map .lbl text',mapLabels);
  const mapNotes=['稳定 · 72','犯罪风险 · 58','研究增益','舰坞产能不足','新信号'];
  each('.map .note text',mapNotes);
  text('.map .lbl[fill]','最大威胁：舰坞补给链');
  html('.map .caption','<span><i class="dot"></i>常规星系</span><span><i class="dot risk"></i>风险星系</span><span><i class="dot ok"></i>态势改善</span>');

  html('.actions .pt','优先事项 <b>4 项</b>');
  const actionCopy=[
    ['恢复舰坞产能','合金与易爆微粒供给已脱节','紧急'],
    ['扩建锻炉星住房','防止犯罪率继续上升','紧急'],
    ['部署深空采矿站','每月 +18 矿物','尽快'],
    ['表决环境协定','银河共同体将在 20 天后表决','表决']
  ];
  document.querySelectorAll('.actions .task').forEach((task,index)=>{
    const copy=actionCopy[index]; if(!copy)return;
    textIn(task,'strong',copy[0]);textIn(task,'small',copy[1]);textIn(task,'.prio',copy[2]);
  });
  text('.advisor span','战略顾问 / NAVI-04');
  text('.advisor p','优先解除“锻炉星 → 舰坞”的供应瓶颈，再考虑扩充舰队。');

  text('#colonyPulseSection .sec-head h2','殖民地动态');
  text('#colonyPulseSection .sec-head p','聚焦最需干预的殖民地。');
  each('#colonyPulseSection .filter',['风险优先','仅显示风险','筛选 ↓']);
  each('#colonyPulseSection .world small',['铸造星球 / Σ-04','都市星球 / β-02','科研星球 / Δ-07','采矿星球 / ρ-11']);
  each('#colonyPulseSection .world-foot span:nth-child(1)',['本周期变化','本周期变化','本周期变化','本周期变化']);
  each('#colonyPulseSection .world-foot span:nth-child(2)',['态势恶化 ↘','持续关注 →','持续改善 ↗','运作良好 ↗']);

  html('#brief .pt','优先处置简报 <b>01 / 紧急</b>');
  text('#brief h3','修复舰坞补给链');
  text('#brief p','易爆微粒储备将在 23 个月后耗尽，届时舰队维护将受到惩罚。这是当前最紧迫的供应瓶颈。');
  each('#brief li',['在锻炉星扩建合金铸造设施','优先建设深空采矿与精炼设施','延后非必要的舰队扩编']);

  function textIn(root,selector,value){const el=root.querySelector(selector);if(el)el.textContent=value;}
})();
