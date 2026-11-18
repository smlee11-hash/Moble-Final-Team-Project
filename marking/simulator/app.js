/* Photo-based layout model. No serial, camera-device or network access. */
'use strict';
(() => {
const $ = id => document.getElementById(id);
const T = window.THREE;
if (!T) { $('render-error').hidden=false; return; }
const cfg={parkX:-43,parkY:0,bedTop:25,waferTop:34,travelLift:12};
const dieXY={D1:[-5.25,5.25],D2:[5.25,5.25],D3:[5.25,-5.25],D4:[-5.25,-5.25]};
const phaseDefs=[
 ['원판 이송','CAM1 결과를 받은 NG 원판을 CAM2 아래로 운반합니다. 펜은 옆으로 빠져 있습니다.','R1 → R2 : 보조 벨트 이송',3],
 ['벨트 정지','원판을 마킹 구역에서 정지시키고 진동이 가라앉기를 기다립니다.','R2 → R1 : BELT_STOPPED',1],
 ['CAM2 위치 측정','기준 마크 3점으로 현재 원판의 회전과 치우침을 구합니다. 불량 목록은 CAM1 결과를 사용합니다.','R5 : CAM2 → 현재 목표 좌표 계산',2],
 ['XY 이동·점 마킹','선택한 다이 위로 펜을 옮겨 내리고 점을 찍습니다. 이동 중에는 펜을 올립니다.','R1 → R5 : MARK / wafer-004',0],
 ['펜 상승·대피','펜을 올리고 원판 밖 대기 위치로 이동합니다. CAM2 촬영 영역을 비웁니다.','R5 : PEN_UP → PARK',1.1],
 ['CAM2 점 확인','마킹 전·후 영상에서 선택한 다이에 새 점이 생겼는지 확인하는 과정을 모사합니다.','R5 : 마킹 전·후 영상 비교',2],
 ['완료 보고','모든 목표의 점 확인 결과를 R1에 보고합니다. 여기서는 가상 성공 결과입니다.','R5 → R1 : DONE / verified',1.1],
 ['원판 배출','R1 허가 후 R2가 벨트를 가동합니다. 펜은 상승·대피 상태를 유지합니다.','R1 → R2 : RELEASE',3]
];
let targets=[],angle=12,offset=3,total=0,time=0,playing=false,phase=0,phaseT=0,lastNow=0;
let frame={x:-43,y:0,lift:12,waferZ:-145,belt:true,marked:[],located:false,verified:false};
const scene=new T.Scene();scene.background=new T.Color('#e7eeeb');scene.fog=new T.Fog('#e7eeeb',680,1400);
scene.add(new T.HemisphereLight(0xffffff,0x697d6f,2));
const sun=new T.DirectionalLight(0xffffff,2.6);sun.position.set(-160,450,150);sun.castShadow=true;sun.shadow.mapSize.set(2048,2048);sun.shadow.camera.left=-340;sun.shadow.camera.right=340;sun.shadow.camera.top=340;sun.shadow.camera.bottom=-340;sun.shadow.camera.far=1000;sun.shadow.normalBias=.3;scene.add(sun);
const fill=new T.DirectionalLight(0xd9edff,1.1);fill.position.set(240,190,-250);scene.add(fill);
const mats={green:new T.MeshStandardMaterial({color:0x12b987,roughness:.48}),darkGreen:new T.MeshStandardMaterial({color:0x0c755c,roughness:.5}),metal:new T.MeshStandardMaterial({color:0xc7d2d4,metalness:.8,roughness:.28}),black:new T.MeshStandardMaterial({color:0x202e32,roughness:.6}),belt:new T.MeshStandardMaterial({color:0x35443f,roughness:.95}),white:new T.MeshStandardMaterial({color:0xf8f6ee,roughness:.85}),blue:new T.MeshStandardMaterial({color:0x1f72be,roughness:.38}),ink:new T.MeshStandardMaterial({color:0xe03e74,roughness:.9}),light:new T.MeshStandardMaterial({color:0xf8ffe5,emissive:0xcceab1,emissiveIntensity:.5})};
function box(parent,w,h,d,x,y,z,mat){const m=new T.Mesh(new T.BoxGeometry(w,h,d),mat);m.position.set(x,y,z);m.castShadow=true;m.receiveShadow=true;parent.add(m);return m;}
function cyl(parent,r,h,x,y,z,mat,r2=r){const m=new T.Mesh(new T.CylinderGeometry(r2,r,h,32),mat);m.position.set(x,y,z);m.castShadow=true;m.receiveShadow=true;parent.add(m);return m;}
function rod(parent,a,b,r=2,mat=mats.metal){const va=new T.Vector3(...a),vb=new T.Vector3(...b);const m=new T.Mesh(new T.CylinderGeometry(r,r,va.distanceTo(vb),16),mat);m.position.copy(va).add(vb).multiplyScalar(.5);m.quaternion.setFromUnitVectors(new T.Vector3(0,1,0),vb.sub(va).normalize());m.castShadow=true;parent.add(m);return m;}
function bolt(p,x,y,z){cyl(p,2,1.2,x,y,z,mats.metal);box(p,2.4,.2,.45,x,y+.65,z,mats.black);}
const floor=box(scene,1800,4,1800,0,-4,0,new T.MeshStandardMaterial({color:0xe1e8e2,roughness:1}));floor.receiveShadow=true;
const grid=new T.GridHelper(1000,40,0xbacbc0,0xcfdad2);grid.position.y=-1.8;scene.add(grid);
// Auxiliary conveyor. No stopper, gate or clamp: R2 stops the belt itself.
const conveyor=new T.Group();scene.add(conveyor);
box(conveyor,104,16,322,0,13,0,mats.black);box(conveyor,94,2,306,0,24,0,mats.belt);
for(const x of [-53,53]){box(conveyor,5,13,326,x,22,0,mats.metal);for(const z of [-125,125])box(conveyor,8,12,12,x,2,z,mats.black);}
for(const z of [-155,155]){let r=cyl(conveyor,8,98,0,17,z,mats.metal);r.rotation.z=Math.PI/2;}
const beltLines=[];for(let z=-150;z<=150;z+=15)beltLines.push(box(conveyor,92,.13,.35,0,25.08,z,new T.MeshStandardMaterial({color:0x4b5a52,roughness:1})));
box(conveyor,18,24,36,70,13,-118,mats.black);cyl(conveyor,6,20,70,29,-118,mats.metal);
// Plotter riser, primary rail and twin stepper carriage, matching the supplied kit silhouette.
const plotter=new T.Group();scene.add(plotter);
for(const z of [-91,91]){box(plotter,99,52,18,-119,26,z,mats.darkGreen);box(plotter,106,5,25,-119,54,z,mats.metal);box(plotter,96,13,24,-119,63,z,mats.green);for(const x of [-157,-81])bolt(plotter,x,70,z);}
for(const x of [-150,-88])rod(plotter,[x,77,-91],[x,77,91],3.1);
for(const x of [-158,-80]){box(plotter,4,2.5,181,x,73,0,mats.black);for(const z of [-89,89])cyl(plotter,6,6,x,74,z,mats.black);}
const carriage=new T.Group();plotter.add(carriage);
box(carriage,100,9,70,-119,85,0,mats.green);
for(const x of [-146,-96]){box(carriage,42,24,42,x,105,0,mats.black);box(carriage,42,5,42,x,119.5,0,mats.metal);box(carriage,42,4,42,x,91,0,mats.metal);for(const dx of [-15.5,15.5])for(const dz of [-15.5,15.5])bolt(carriage,x+dx,122.7,dz);cyl(carriage,5,4,x,124,0,mats.metal);rod(carriage,[x,110,22],[x,110,28],2.6,mats.black);}
// Horizontal reach rods move with the secondary axis; pen holder at their front end.
const arm=new T.Group();carriage.add(arm);
for(const z of [-12,12])rod(arm,[-157,78,z],[-3,78,z],2.4);
box(arm,158,3,4,-80,72,0,mats.black);box(arm,14,15,36,-153,78,0,mats.green);box(arm,16,18,38,-5,78,0,mats.green);
for(const z of [-12,12])cyl(arm,3.3,8,-5,90,z,mats.metal);
box(arm,12,18,29,1,67,0,mats.green);
const pen=new T.Group();arm.add(pen);cyl(pen,3.7,53,0,69,0,mats.black);cyl(pen,4.4,5,0,97,0,mats.metal);cyl(pen,.5,8,0,38,0,mats.black,2);cyl(pen,.4,.6,0,34.1,0,mats.ink);
// Blue pen-lift microservo, horn and representative linkage.
box(arm,12,19,23,-13,57,19,mats.blue);let horn=cyl(arm,2.5,5,-5,61,19,mats.white);horn.rotation.z=Math.PI/2;box(arm,3,3,17,-2,61,12,mats.white);
const curve=new T.CatmullRomCurve3([new T.Vector3(-130,115,24),new T.Vector3(-110,137,38),new T.Vector3(-65,108,40),new T.Vector3(-13,60,32)]);const cable=new T.Mesh(new T.TubeGeometry(curve,36,1.2,6,false),new T.MeshStandardMaterial({color:0xec8a24}));carriage.add(cable);
box(plotter,34,4,35,-119,59,-111,mats.darkGreen);box(plotter,18,4,21,-119,63,-111,mats.black);box(plotter,9,5,6,-119,64,-130,mats.metal);
// Fixed camera bridge. It is not bolted to either moving axis.
const camRig=new T.Group();scene.add(camRig);
for(const x of [-68,68]){box(camRig,9,232,9,x,116,61,mats.metal);box(camRig,29,5,25,x,1,61,mats.black);box(camRig,4,231,1,x,116,56,mats.black);}
box(camRig,145,10,10,0,233,61,mats.metal);box(camRig,10,10,65,0,233,25,mats.metal);
box(camRig,31,19,32,0,214,0,mats.black);cyl(camRig,8,10,0,199,0,mats.black);cyl(camRig,5.8,1,0,193.5,0,new T.MeshStandardMaterial({color:0x3488a9,metalness:.6,roughness:.1}));
for(const x of [-37,37]){box(camRig,11,8,72,x,177,0,mats.white);box(camRig,8,.7,65,x,172.4,0,mats.light);rod(camRig,[x,181,33],[x,228,61],2,mats.metal);}
const fovGroup=new T.Group();scene.add(fovGroup);
const fovPts=[];for(const [x,z] of [[-43,-43],[43,-43],[43,43],[-43,43]]){fovPts.push(new T.Vector3(0,193,0),new T.Vector3(x,34.5,z));}
for(const [a,b] of [[[-43,-43],[43,-43]],[[43,-43],[43,43]],[[43,43],[-43,43]],[[-43,43],[-43,-43]]])fovPts.push(new T.Vector3(a[0],34.5,a[1]),new T.Vector3(b[0],34.5,b[1]));
const fovLines=new T.LineSegments(new T.BufferGeometry().setFromPoints(fovPts),new T.LineBasicMaterial({color:0x449bc3,transparent:true,opacity:.35}));fovGroup.add(fovLines);
const fovPlane=new T.Mesh(new T.PlaneGeometry(86,86),new T.MeshBasicMaterial({color:0x79b9db,opacity:.08,transparent:true,depthWrite:false,side:T.DoubleSide}));fovPlane.rotation.x=-Math.PI/2;fovPlane.position.y=34.3;fovGroup.add(fovPlane);
// Wafer with four stepped three-track dies and three orientation fiducials.
const wafer=new T.Group();scene.add(wafer);cyl(wafer,20,8,0,0,0,mats.white);
const texCanvas=document.createElement('canvas');texCanvas.width=1024;texCanvas.height=1024;const tc=texCanvas.getContext('2d');
function stickerTexture(){
 tc.fillStyle='#fafaf4';tc.fillRect(0,0,1024,1024);tc.save();tc.translate(512,512);tc.scale(1024/25,-1024/25);
 tc.lineCap='square';tc.lineJoin='miter';
 const paths=[[[-3.1,2.65],[-1.6,2.65],[-1.6,1.75],[3.1,1.75]],[[-3.1,0],[3.1,0]],[[-3.1,-2.65],[1.6,-2.65],[1.6,-1.75],[3.1,-1.75]]];
 for(const [id,[dx,dy]] of Object.entries(dieXY)){
  tc.strokeStyle='#b7bcb7';tc.lineWidth=.09;tc.strokeRect(dx-4.25,dy-4.25,8.5,8.5);
  tc.strokeStyle='#1a2420';tc.fillStyle='#1a2420';tc.lineWidth=.57;
  for(let k=0;k<paths.length;k++){const p=paths[k];tc.beginPath();p.forEach(([x,y],i)=>i?tc.lineTo(dx+x,dy+y):tc.moveTo(dx+x,dy+y));tc.stroke();for(const [x,y] of [p[0],p[p.length-1]])tc.fillRect(dx+x-.6,dy+y-.55,1.2,1.1);}
 }
 tc.lineWidth=.25;tc.strokeStyle='#17251e';tc.beginPath();tc.arc(-10.5,10.5,.65,0,Math.PI*2);tc.stroke();
 for(const [x,y] of [[10.5,10.5],[-10.5,-10.5]]){tc.beginPath();tc.arc(x,y,.65,0,Math.PI*2);tc.fill();}
 tc.restore();tc.fillStyle='#17251e';tc.font='bold 43px Arial';tc.fillText('04',390,983);for(let k=0;k<6;k++){tc.strokeStyle='#17251e';tc.lineWidth=3;tc.strokeRect(585+k*36,947,26,26);if(k===3)tc.fillRect(585+k*36,947,26,26);}
 const tex=new T.CanvasTexture(texCanvas);tex.colorSpace=T.SRGBColorSpace;tex.anisotropy=4;return tex;
}
const paper=new T.Mesh(new T.PlaneGeometry(25,25),new T.MeshStandardMaterial({map:stickerTexture(),roughness:.95,side:T.DoubleSide}));paper.rotation.x=-Math.PI/2;paper.position.y=4.12;paper.receiveShadow=true;wafer.add(paper);
box(wafer,2,.15,1.3,0,4.13,-19,mats.black);
const dots={};for(const [id,[x,y]] of Object.entries(dieXY)){dots[id]=cyl(wafer,.72,.09,x,4.22,-y,mats.ink);dots[id].visible=false;}
const targetGroup=new T.Group();scene.add(targetGroup);
const targetRings={};for(const id of Object.keys(dieXY)){const ring=new T.Mesh(new T.RingGeometry(1.4,1.6,32),new T.MeshBasicMaterial({color:0xe2356b,side:T.DoubleSide,transparent:true,opacity:.7}));ring.rotation.x=-Math.PI/2;targetGroup.add(ring);targetRings[id]=ring;}
const pathMat=new T.LineDashedMaterial({color:0xc5376d,dashSize:2,gapSize:1.6,transparent:true,opacity:.65});let path=null;
// Direction arrow: conveyor material flow along +Z.
const arrow=new T.ArrowHelper(new T.Vector3(0,0,1),new T.Vector3(81,3,-125),55,0x17876a,10,6);scene.add(arrow);
const mainCamera=new T.PerspectiveCamera(38,1,.5,2200);const target=new T.Vector3(-47,72,0);
let orbit={theta:Math.PI*.23,phi:Math.PI*.32,radius:640};
function setView(view){const presets={iso:[.77*Math.PI,.32*Math.PI,640,-47,72,0],top:[0,.005,630,-47,30,0],side:[.5*Math.PI,.48*Math.PI,510,-50,99,0],plotter:[.7*Math.PI,.28*Math.PI,430,-112,88,0]};const p=presets[view]||presets.iso;[orbit.theta,orbit.phi,orbit.radius]=p;target.set(p[3],p[4],p[5]);document.querySelectorAll('[data-view]').forEach(b=>b.classList.toggle('active',b.dataset.view===view));updateOrbit();}
function updateOrbit(){mainCamera.position.set(target.x+orbit.radius*Math.sin(orbit.phi)*Math.sin(orbit.theta),target.y+orbit.radius*Math.cos(orbit.phi),target.z+orbit.radius*Math.sin(orbit.phi)*Math.cos(orbit.theta));mainCamera.lookAt(target);}
let renderer,camRenderer;
try{renderer=new T.WebGLRenderer({antialias:true,preserveDrawingBuffer:true});renderer.setPixelRatio(Math.min(devicePixelRatio,2));renderer.shadowMap.enabled=true;renderer.shadowMap.type=T.PCFSoftShadowMap;renderer.outputColorSpace=T.SRGBColorSpace;renderer.toneMapping=T.ACESFilmicToneMapping;renderer.toneMappingExposure=1.05;$('viewport').append(renderer.domElement);camRenderer=new T.WebGLRenderer({canvas:$('cam-view'),antialias:true});camRenderer.outputColorSpace=T.SRGBColorSpace;camRenderer.toneMapping=T.ACESFilmicToneMapping;}catch(e){$('render-error').hidden=false;console.error(e);return;}
const camCamera=new T.OrthographicCamera(-31,31,24.8,-24.8,.1,200);camCamera.position.set(0,187,0);camCamera.up.set(0,0,-1);camCamera.lookAt(0,34,0);camRenderer.setSize(640,512,false);
const overlay=document.createElement('canvas');overlay.width=640;overlay.height=512;overlay.style.cssText='position:absolute;inset:0;width:100%;height:100%;pointer-events:none';$('cam-view').parentElement.append(overlay);const oc=overlay.getContext('2d');
const labelSpecs=[['固定 CAM2 + 조명',[0,248,0],'camera'],['2개 스텝모터',[-119,137,0],''],['1차 레일',[-150,85,-83],''],['전방 펜 팔',[-62,89,12],''],['펜 · 승강 서보',[0,111,0],'pen'],['높이 받침대',[-133,39,93],''],['R2 보조 컨베이어',[28,36,137],'']];labelSpecs[0][0]='고정 CAM2 + 조명';
const labels=labelSpecs.map(([text,pos,cls])=>{const el=document.createElement('div');el.className='label '+cls;el.textContent=text;$('labels').append(el);return {el,pos:new T.Vector3(...pos)};});
const ns='http://www.w3.org/2000/svg';const leaderSvg=document.createElementNS(ns,'svg');leaderSvg.style.cssText='position:absolute;inset:0;width:100%;height:100%;overflow:visible';$('labels').prepend(leaderSvg);const leaders=labels.map(()=>{const line=document.createElementNS(ns,'line');line.setAttribute('stroke','#6b8b7c');line.setAttribute('stroke-width','.8');leaderSvg.append(line);return line;});
function worldXY(x,y){const a=angle*Math.PI/180;return{x:offset+Math.cos(a)*x-Math.sin(a)*y,y:Math.sin(a)*x+Math.cos(a)*y};}
function lerp(a,b,t){return a+(b-a)*t;}function smooth(t){return t*t*(3-2*t);}function mix(a,b,t){return{x:lerp(a.x,b.x,t),y:lerp(a.y,b.y,t)};}
function rebuild(){targets=[...document.querySelectorAll('.die:checked')].map(el=>({id:el.value,...worldXY(...dieXY[el.value])}));angle=+$('angle').value;offset=+$('offset').value;targets=targets.map(p=>({id:p.id,...worldXY(...dieXY[p.id])}));phaseDefs[3][3]=Math.max(.8,targets.length*2.2);total=phaseDefs.reduce((n,p)=>n+p[3],0);$('angle-val').textContent=angle+'°';$('offset-val').textContent=offset+' mm';if(path){scene.remove(path);path.geometry.dispose();}const pts=[new T.Vector3(cfg.parkX,46,0),...targets.map(p=>new T.Vector3(p.x,46,-p.y)),new T.Vector3(cfg.parkX,46,0)];path=new T.Line(new T.BufferGeometry().setFromPoints(pts),pathMat);path.computeLineDistances();scene.add(path);reset();}
function reset(){time=0;playing=false;lastNow=0;updateState();updateUI();}
function phaseAt(t){let acc=0;for(let i=0;i<phaseDefs.length;i++){if(t<acc+phaseDefs[i][3]||i===phaseDefs.length-1)return[i,Math.min(phaseDefs[i][3],t-acc)];acc+=phaseDefs[i][3];}return[7,3];}
function updateState(){[phase,phaseT]=phaseAt(time);const p=phaseT/phaseDefs[phase][3];frame={x:cfg.parkX,y:cfg.parkY,lift:12,waferZ:0,belt:false,marked:[],located:phase>=3,verified:phase>=6};
 if(phase===0){frame.waferZ=lerp(-145,0,smooth(p));frame.belt=true;}
 if(phase===2)frame.located=p>.55;
 if(phase===3){const i=Math.min(targets.length-1,Math.floor(phaseT/2.2));const sub=phaseT-i*2.2;const dest=targets[i];const prev=i>0?targets[i-1]:{x:cfg.parkX,y:0};if(dest){const t=smooth(Math.min(sub/.8,1));Object.assign(frame,mix(prev,dest,t));if(sub>=.8&&sub<1.15)frame.lift=12*(1-smooth((sub-.8)/.35));else if(sub>=1.15&&sub<1.55)frame.lift=0;else if(sub>=1.55)frame.lift=12*smooth(Math.min((sub-1.55)/.35,1));frame.marked=targets.slice(0,i+(sub>=1.4?1:0)).map(t=>t.id);}}
 if(phase>=4){frame.marked=targets.map(t=>t.id);if(phase===4&&targets.length){Object.assign(frame,mix(targets[targets.length-1],{x:cfg.parkX,y:0},smooth(p)));}}
 if(phase===7){frame.waferZ=lerp(0,145,smooth(p));frame.belt=true;}
 wafer.position.set(offset,30,frame.waferZ);wafer.rotation.y=angle*Math.PI/180;carriage.position.z=-frame.y;arm.position.x=frame.x;pen.position.y=frame.lift;
 Object.entries(dots).forEach(([id,m])=>m.visible=frame.marked.includes(id));
 for(const [id,r] of Object.entries(targetRings)){const q=worldXY(...dieXY[id]);r.position.set(q.x,34.6,-q.y);r.visible=frame.located&&phase<7&&targets.some(t=>t.id===id);}
 path.visible=$('show-path').checked&&phase>=3&&phase<7;fovGroup.visible=$('show-fov').checked;
 // Virtual belt lines only animate while the simulated R2 conveyor runs.
 let travel=0;if(phase===0)travel=145+frame.waferZ;else if(phase<7)travel=145;else travel=145+frame.waferZ;beltLines.forEach((m,i)=>m.position.z=((i*15+travel)%300)-150);
}
function updateUI(){
 $('play').textContent=playing?'Ⅱ 일시 정지':time>=total?'↻ 다시 재생':'▶ 자동 재생';$('phase-name').textContent=String(phase+1).padStart(2,'0')+' · '+phaseDefs[phase][0];$('phase-index').textContent=(phase+1)+' / 8';$('phase-desc').textContent=phaseDefs[phase][1];$('signal').textContent=phaseDefs[phase][2];$('clock').textContent=time.toFixed(1).padStart(4,'0')+' s';$('belt-state').textContent=frame.belt?'이송 중':'정지';$('pen-state').textContent=frame.lift<.5?'접촉 / 점 찍기':frame.lift<11.8?'승강 중':'상승';$('xy').textContent=frame.x.toFixed(1)+' / '+frame.y.toFixed(1);$('count').textContent=(frame.verified?targets.length:0)+' / '+targets.length;
 $('cam-status').textContent=phase===2?'위치 측정':phase===5?'점 확인':frame.verified?'가상 확인 완료':'가상 영상';
 $('cam-note').textContent=phase===2?`회전 ${angle}° / X 치우침 ${offset} mm → 선택한 다이 ${targets.length}개 좌표 변환`:phase===3?'펜 접촉 중에는 벨트가 정지합니다. 분홍 점은 새로 찍힌 잉크입니다.':phase>=5&&phase<7?`가상 전·후 비교: ${targets.length}개 중 ${frame.verified?targets.length:'확인 중'} / 실제 영상 검사 아님`:'촬영은 펜을 원판 밖으로 뺀 상태에서 진행합니다.';
 $('timeline').innerHTML=phaseDefs.map((p,i)=>`<div class="phase ${i===phase?'current':i<phase?'done':''}"><b>${String(i+1).padStart(2,'0')}</b>${p[0]}</div>`).join('');
}
function cameraOverlay(){
 oc.clearRect(0,0,640,512);oc.strokeStyle='#92b3a340';oc.lineWidth=1;oc.beginPath();oc.moveTo(320,0);oc.lineTo(320,512);oc.moveTo(0,256);oc.lineTo(640,256);oc.stroke();
 function proj(x,y,z){const v=new T.Vector3(x,y,z).project(camCamera);return[(v.x+1)*320,(1-v.y)*256];}
 if(frame.located&&phase<7){for(const [id,[x,y]]of Object.entries(dieXY)){const corners=[[-4.25,-4.25],[4.25,-4.25],[4.25,4.25],[-4.25,4.25]].map(([dx,dy])=>{const w=worldXY(x+dx,y+dy);return proj(w.x,34.5,-w.y);});const ng=targets.some(t=>t.id===id);oc.strokeStyle=ng?'#ff6391':'#39b89b';oc.lineWidth=2;oc.beginPath();corners.forEach(([u,v],i)=>i?oc.lineTo(u,v):oc.moveTo(u,v));oc.closePath();oc.stroke();const q=worldXY(x,y);const[u,v]=proj(q.x,34.5,-q.y);oc.fillStyle=ng?'#ef477e':'#168a70';oc.font='bold 17px Arial';oc.fillText(id,u-12,v-21);if(ng){oc.strokeStyle='#ef477e';oc.beginPath();oc.moveTo(u-7,v);oc.lineTo(u+7,v);oc.moveTo(u,v-7);oc.lineTo(u,v+7);oc.stroke();if(frame.verified){oc.fillStyle='#087a56';oc.font='bold 14px Arial';oc.fillText('OK',u+11,v+5);}}}}
 oc.fillStyle='#113b2b';oc.font='14px Consolas';if(phase>=2&&phase<7)oc.fillText(`θ ${angle}°  X ${offset} mm`,14,491);
}
function render(){
 const v=$('viewport');const w=v.clientWidth,h=v.clientHeight;if(renderer.domElement.width!==Math.round(w*renderer.getPixelRatio())||renderer.domElement.height!==Math.round(h*renderer.getPixelRatio())){renderer.setSize(w,h,false);mainCamera.aspect=w/h;mainCamera.updateProjectionMatrix();}
 updateOrbit();renderer.render(scene,mainCamera);
 const fv=fovGroup.visible,pv=path.visible,tv=targetGroup.visible;fovGroup.visible=false;path.visible=false;targetGroup.visible=false;camRenderer.render(scene,camCamera);fovGroup.visible=fv;path.visible=pv;targetGroup.visible=tv;cameraOverlay();
 const placed=[];labels.forEach((l,i)=>{const pos=l.pos.clone();if(i===1)pos.z-=frame.y;if(i===3){pos.x+=frame.x;pos.z-=frame.y;}if(i===4){pos.x+=frame.x;pos.z-=frame.y;}pos.project(mainCamera);const show=$('show-labels').checked&&pos.z<1&&pos.x>-1&&pos.x<1&&pos.y>-1&&pos.y<1;l.el.style.display=show?'':'none';leaders[i].style.display=show?'':'none';if(!show)return;const ax=(pos.x*.5+.5)*w,ay=(-pos.y*.5+.5)*h;const lw=l.el.offsetWidth,lh=l.el.offsetHeight;let x=Math.max(lw/2+8,Math.min(w-lw/2-8,ax)),y=ay-14;let rect;for(let k=0;k<12;k++){rect={x:x-lw/2,y:y-lh,w:lw,h:lh};if(!placed.some(p=>rect.x<p.x+p.w+5&&rect.x+rect.w+5>p.x&&rect.y<p.y+p.h+5&&rect.y+rect.h+5>p.y))break;y-=lh+7;}y=Math.max(lh+6,y);placed.push({x:x-lw/2,y:y-lh,w:lw,h:lh});l.el.style.left=x+'px';l.el.style.top=y+'px';leaders[i].setAttribute('x1',ax);leaders[i].setAttribute('y1',ay);leaders[i].setAttribute('x2',x);leaders[i].setAttribute('y2',y);});
}
function animate(now){if(playing&&lastNow){time=Math.min(total,time+Math.min((now-lastNow)/1000,.1)*+$('speed').value);if(time>=total)playing=false;updateState();updateUI();}lastNow=now;render();requestAnimationFrame(animate);}
let drag=null;renderer.domElement.addEventListener('pointerdown',e=>{drag={x:e.clientX,y:e.clientY};renderer.domElement.setPointerCapture(e.pointerId);});renderer.domElement.addEventListener('pointermove',e=>{if(!drag)return;orbit.theta-=(e.clientX-drag.x)*.007;orbit.phi=Math.max(.005,Math.min(1.52,orbit.phi+(e.clientY-drag.y)*.006));drag={x:e.clientX,y:e.clientY};document.querySelectorAll('[data-view]').forEach(b=>b.classList.remove('active'));});renderer.domElement.addEventListener('pointerup',()=>drag=null);renderer.domElement.addEventListener('pointercancel',()=>drag=null);renderer.domElement.addEventListener('wheel',e=>{e.preventDefault();orbit.radius=Math.max(230,Math.min(1100,orbit.radius*Math.exp(e.deltaY*.001)));},{passive:false});
document.querySelectorAll('[data-view]').forEach(b=>b.addEventListener('click',()=>setView(b.dataset.view)));
document.querySelectorAll('.die').forEach(el=>el.addEventListener('change',rebuild));for(const id of ['angle','offset'])$(id).addEventListener('input',rebuild);
for(const id of ['show-path','show-fov'])$(id).addEventListener('change',updateState);
$('play').addEventListener('click',()=>{if(time>=total){time=0;updateState();}playing=!playing;lastNow=0;updateUI();});$('reset').addEventListener('click',reset);
$('step').addEventListener('click',()=>{playing=false;let start=phaseDefs.slice(0,phase+1).reduce((n,p)=>n+p[3],0);time=Math.min(start+.001,total);updateState();updateUI();});
$('capture').addEventListener('click',()=>{render();const a=document.createElement('a');a.download='R5_플로터_CAM2_3D.png';a.href=renderer.domElement.toDataURL('image/png');a.click();});
window.__r5sim={seek(t){playing=false;time=Math.max(0,Math.min(total,t));updateState();updateUI();render();},state(){return{time,total,phase,phaseT,targets:targets.map(p=>({...p})),...frame,webgl:!!renderer.getContext(),vertices:renderer.info.render.triangles};},setView,phaseDefs,render};
setView('iso');rebuild();requestAnimationFrame(animate);
})();
