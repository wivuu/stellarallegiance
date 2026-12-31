# Draws the website's star charts from the map files: public-lobby/wwwroot/maps/<map>.svg (with sector names),
# <map>-plain.svg (without) and <map>-small.svg (a thumbnail). Run it again after adding or changing a map:
#   uv run --with pyyaml --with fonttools --with numpy --with contourpy python tools/star-charts/charts.py
# --routes also prints the gate routes as path data, for the moving ships in public-lobby/Styles/app.css.
# The file name comes from the map's NAME, the only thing the lobby knows about a match's map (Pages/WebArt.cs).
import yaml,math,random,json,glob,os,re,sys,numpy as np
from contourpy import contour_generator
from fontTools.ttLib import TTFont
from fontTools.pens.svgPathPen import SVGPathPen
from fontTools.pens.transformPen import TransformPen
R=os.path.abspath(os.path.join(os.path.dirname(__file__),'..','..'))+'/'; OUT=R+'public-lobby/wwwroot/maps/'
os.makedirs(OUT,exist_ok=True)
font=TTFont(R+'launcher/App/Assets/Fonts/Saira-Regular.ttf'); gs=font.getGlyphSet(); cmap=font.getBestCmap(); upm=font['head'].unitsPerEm
def width(t,s): return sum(gs[cmap[ord(c)]].width for c in t)*s/upm
def text(t,cx,base,s):
    x=cx-width(t,s)/2; pen=SVGPathPen(gs,ntos=lambda v:f'{v:.1f}'.rstrip('0').rstrip('.'))
    for c in t:
        g=gs[cmap[ord(c)]]; g.draw(TransformPen(pen,(s/upm,0,0,-s/upm,x,base))); x+=g.width*s/upm
    return pen.getCommands()
GROUND=(12,17,23); TEAM=['#A9C6EC','#F0B0A1']
hexc=lambda c:'#%02x%02x%02x'%tuple(max(0,min(255,round(v))) for v in c)
def pastel(c):
    p=max(max(c),.01); return tuple((v/p*.6+.4)*.82*255 for v in c)
mix=lambda a,b,t:tuple(x+(y-x)*t for x,y in zip(a,b))
f=lambda v:f'{v:.1f}'.rstrip('0').rstrip('.')
def load(path):
    y=yaml.safe_load(open(path)); sec=[]
    for s in y['sectors']:
        e=s.get('environment') or {}; n=e.get('nebula') or {}; a=s.get('asteroids') or 'field'
        r=s.get('radius') or y.get('sector-radius',700)*2.25
        pl=max(e.get('planets') or [],key=lambda p:p.get('radius',1),default=None)
        d=e.get('dust')
        sec.append(dict(id=s['id'],name=s['name'],r=r,p=(s['map-pos'][0],-s['map-pos'][1]),home=(s.get('garrison') or {}).get('team'),
          ast=a,dens=s.get('asteroid-density',1)*(0 if a=='none' else 1),dust=(d or {}).get('amount',0),dcol=(d or {}).get('color',[.3,.3,.3]),
          sun=(e.get('sun') or {}).get('color',[1,.95,.85]),sky=n.get('color-a',[.4,.45,.6]),planet=pl['type'] if pl else None,pc=(pl or {}).get('color-a')))
    return y['name'],sec,y['links']
PCOL={'gas-giant':[.8,.65,.45],'rocky':[.55,.52,.48],'terran':[.3,.5,.75],'ice':[.7,.82,.95],'lava':[.9,.4,.2]}
def layout(sec,links):
    P=np.array([s['p'] for s in sec],float); P-=(P.min(0)+P.max(0))/2; P/=max(np.hypot(*P.T).max(),.001)
    L=max(s['r'] for s in sec); sp=240
    while True:
        k=70/L
        for i in range(len(sec)):
            for j in range(i): k=min(k,(np.hypot(*(P[i]-P[j]))*sp-28)/(sec[i]['r']+sec[j]['r']))
        k=max(k,6/L)
        if sp<=60 or all(np.hypot(*P[i])*sp+sec[i]['r']*k+22<=281 for i in range(len(sec))): break
        sp-=4
    at=P*sp; rad=[s['r']*k for s in sec]; ix={s['id']:i for i,s in enumerate(sec)}; out=[]
    for a,b in links:
        i,j=ix[a],ix[b]; A,B=at[i],at[j]; d=(B-A)/np.hypot(*(B-A)); side=np.array([d[1],-d[0]]); bend=0
        for m in range(len(sec)):
            if m in(i,j): continue
            al=(at[m]-A)@(B-A)/((B-A)@(B-A))
            if not .05<al<.95: continue
            off=(at[m]-A)@side; clear=rad[m]+12
            if abs(off)<clear: bend=off-clear if off>0 else off+clear
        C=(A+B)/2+side*bend*2; pts=[]
        for q in range(241):
            t=q/240; p=(A*(1-t)+C*t)*(1-t)+(C*(1-t)+B*t)*t
            if np.hypot(*(p-A))>=rad[i] and np.hypot(*(p-B))>=rad[j]: pts.append(p)
        out.append(np.array(pts))
    return at,rad,out
def pathof(pts,n=12):
    idx=np.linspace(0,len(pts)-1,n if len(pts)>2 else 2).round().astype(int); return 'M'+'L'.join(f'{f(pts[i][0])} {f(pts[i][1])}' for i in idx)
def sectors(sec,at,rad,o,detail):
    most=max(s['dens']*s['r']**2 for s in sec) or 1
    for s,(x,y),r in zip(sec,at,rad):
        o.append(f'<circle cx="{f(x)}" cy="{f(y)}" r="{f(r)}" fill="#0C1117" fill-opacity=".82"/>')
        col=TEAM[s['home']] if s['home'] is not None else None
        if col: o.append(f'<circle cx="{f(x)}" cy="{f(y)}" r="{f(r)}" fill="{col}" fill-opacity=".08"/>')
        if s['dust']:
            d='';q=math.sqrt(.5); st=3.4 if detail else 6; k=math.ceil(-r/st)*st
            while k<r:
                h=math.sqrt(max(r*r-k*k,0)); mx,my=x+q*k,y+q*k; d+=f'M{f(mx-q*h)} {f(my+q*h)}L{f(mx+q*h)} {f(my-q*h)}'; k+=st
            o.append(f'<path d="{d}" stroke="{hexc(pastel(s["dcol"]))}" stroke-opacity="{.18+.3*s["dust"]:.2f}" stroke-width=".9"/>')
        rnd=random.Random(s['id']*977+5); n=math.ceil((160 if detail else 34)*min(1,r/60)*s['dens']*s['r']**2/most); d=['','']
        if s['ast']!='none':
            for _ in range(n):
                g=.58+.26*rnd.random() if s['ast']=='belt' else math.sqrt(.03+.85*rnd.random()); a=rnd.random()*math.tau
                d[rnd.random()<.25]+=f'M{f(x+g*r*math.cos(a))} {f(y+g*r*math.sin(a))}h0'
            for dd,w in zip(d,(1.2,1.9) if detail else (2.4,3)):
                if dd: o.append(f'<path d="{dd}" stroke="#D5DDE2" stroke-opacity=".72" stroke-width="{w}" stroke-linecap="round"/>')
        sw=1 if detail else 3.2
        o.append(f'<circle cx="{f(x)}" cy="{f(y)}" r="{f(r)}" stroke="{col or "#E3EAEE"}" stroke-opacity="{1 if col else (.7 if detail else .9)}" stroke-width="{f((1.7 if col else 1.2)*sw)}"/>')
        if col: o.append(f'<circle cx="{f(x)}" cy="{f(y)}" r="{f(r+4*sw)}" stroke="{col}" stroke-opacity=".5" stroke-width="{sw}"/>')
        sr=max(2.2,min(6,r*.075))*(1 if detail else 2.2)
        o.append(f'<circle cx="{f(x)}" cy="{f(y)}" r="{f(sr+2.5)}" fill="#0C1117"/><circle cx="{f(x)}" cy="{f(y)}" r="{f(sr)}" fill="{hexc([(v+(1-v)*.35)*255 for v in s["sun"]])}"/>')
        if s['planet'] and detail:
            pr=max(3,min(9,r*.13))*(1.25 if s['planet']=='gas-giant' else 1); day=pastel(s['pc'] or PCOL[s['planet']]); px,py=x+r*.396,y-r*.396
            o.append(f'<circle cx="{f(px)}" cy="{f(py)}" r="{f(pr+2)}" fill="#0C1117"/><circle cx="{f(px)}" cy="{f(py)}" r="{f(pr)}" fill="{hexc(mix(day,GROUND,.68))}"/><circle cx="{f(px-pr*.14)}" cy="{f(py+pr*.14)}" r="{f(pr*.8)}" fill="{hexc(day)}"/>')
            if s['planet']=='gas-giant':
                o.append(f'<path d="'+''.join(f'M{f(px-pr*.92*math.sqrt(1-k*k))} {f(py+k*pr)}H{f(px+pr*.92*math.sqrt(1-k*k))}' for k in(-.4,.05,.45))+f'" stroke="{hexc(mix(day,GROUND,.45))}"/>')
def gates(L,o,h):
    for p in L:
        for q in(p[0],p[-1]): o.append(f'<path d="M{f(q[0])} {f(q[1]-h)}l{h} {h}l-{h} {h}l-{h} -{h}z" fill="#0C1117" stroke="#EDF1F3" stroke-width="{1.2 if h<7 else 2}"/>')
def big(name,sec,links):
    at,rad,L=layout(sec,links); o=[]
    o.append('<defs><radialGradient id="g"><stop offset="0" stop-color="#151C24"/><stop offset=".75" stop-color="#10161D"/><stop offset="1" stop-color="#0D1218"/></radialGradient><clipPath id="c"><circle r="299"/></clipPath></defs><circle r="300" fill="url(#g)" fill-opacity=".9"/>')
    # contours
    rs=np.random.RandomState(sum(map(ord,name))); g=np.linspace(-300,300,81); X,Y=np.meshgrid(g,g); Z=np.zeros_like(X)
    for _ in range(26):
        a=rs.rand()*math.tau; w=rs.uniform(.006,.021); Z+=np.sin((X*math.cos(a)+Y*math.sin(a))*w+rs.rand()*math.tau)*(.012/w)**.8
    Z/=np.abs(Z).max(); cg=contour_generator(X,Y,Z); o.append('<g clip-path="url(#c)" stroke-width="1" stroke-opacity=".24">')
    for lv in(-.6,-.42,-.25,-.08,.08,.25,.42,.6):
        for ln in cg.lines(lv):
            for k in range(0,len(ln)-1,14):
                seg=ln[k:k+15]
                m=seg[len(seg)//2]
                if np.hypot(*m)>330: continue
                w=[1/(((m-a)@(m-a))+900)**2 for a in at]; c=np.average([pastel(s['sky']) for s in sec],axis=0,weights=w)
                o.append(f'<path d="M'+'L'.join(f'{f(a)} {f(b)}' for a,b in seg[::2] if True)+(f'L{f(seg[-1][0])} {f(seg[-1][1])}')+f'" stroke="{hexc(c)}"/>')
    # graticule
    ax,az=math.radians(38),math.radians(-14); d=''
    def proj(lat,lon):
        la,lo=math.radians(lat),math.radians(lon); v=np.array([math.cos(la)*math.sin(lo),math.sin(la),math.cos(la)*math.cos(lo)])
        v=np.array([v[0]*math.cos(az)-v[1]*math.sin(az),v[0]*math.sin(az)+v[1]*math.cos(az),v[2]])
        v=np.array([v[0],v[1]*math.cos(ax)-v[2]*math.sin(ax),v[1]*math.sin(ax)+v[2]*math.cos(ax)])
        return None if v[2]<-.4 else v[:2]*430/max(1+v[2],.05)
    def trace(pl):
        global_d='';up=True
        for p in pl:
            if p is None or np.hypot(*p)>330: up=True; continue
            global_d+=('M' if up else 'L')+f'{f(p[0])} {f(p[1])}'; up=False
        return global_d
    for lon in range(0,360,15): d+=trace([proj(t,lon) for t in range(-78,79,6)])
    for lat in range(-75,76,15): d+=trace([proj(lat,t) for t in range(0,361,6)])
    o.append(f'<path d="{d}" stroke="#9FB2C0" stroke-opacity=".7"/></g>'.replace('stroke-opacity=".7"','stroke-opacity=".17"'))
    rnd=random.Random(41); d=''
    for _ in range(150):
        a=rnd.random()*math.tau;q=math.sqrt(rnd.random())*296; d+=f'M{f(q*math.cos(a))} {f(q*math.sin(a))}h0'
    o.append(f'<path d="{d}" stroke="#DCE6EE" stroke-opacity=".5" stroke-width="1.2" stroke-linecap="round"/>')
    tick=lambda a,r1,r2:f'M{f(r1*math.cos(math.radians(a)))} {f(r1*math.sin(math.radians(a)))}L{f(r2*math.cos(math.radians(a)))} {f(r2*math.sin(math.radians(a)))}'
    o.append('<g stroke="#C6D0D7"><circle r="300" stroke-opacity=".55"/><circle r="310" stroke-opacity=".32"/><circle r="314" stroke-opacity=".32"/>')
    o.append(f'<path stroke-opacity=".32" d="{"".join(tick(a,306.5,310) for a in range(0,360,2))}"/><path stroke-opacity=".65" d="{"".join(tick(a,292 if a%90==0 else 300,310 if a%90==0 else 305) for a in range(0,360,10))}"/>')
    c=math.tau*312/36; o.append(f'<circle r="312" stroke-opacity=".42" stroke-width="3" stroke-dasharray="{c:.3f}"/></g>')
    for p in L: o.append(f'<path d="{pathof(p,24)}" stroke="#0C1117" stroke-opacity=".6" stroke-width="5"/><path d="{pathof(p,24)}" stroke="#E3EAEE" stroke-opacity=".8" stroke-width="1.2"/>')
    sectors(sec,at,rad,o,True); gates(L,o,5)
    allp=np.concatenate(L); taken=[]
    for i,s in enumerate(sec):
        sz=17; w=width(s['name'],sz)+8; best=None
        for q,(dx,dy) in enumerate([(0,-(rad[i]+13+(4 if s['home'] is not None else 0))),(0,rad[i]+22+(4 if s['home'] is not None else 0)),(w/2+rad[i]+6,5),(-(w/2+rad[i]+6),5),(w*.36,-(rad[i]+11)),(-w*.36,-(rad[i]+11)),(w*.36,rad[i]+20),(-w*.36,rad[i]+20),(w/2+7,rad[i]+19),(-w/2-7,rad[i]+19),(w/2+7,-(rad[i]+9)),(-w/2-7,-(rad[i]+9))]):
            cx,by=at[i][0]+dx,at[i][1]+dy; x0,x1,y0,y1=cx-w/2,cx+w/2,by-14,by+5
            c=q*.5+sum(1 for p in allp if x0<p[0]<x1 and y0<p[1]<y1)*12
            c+=sum(500 for a,b in((x0,y0),(x1,y0),(x0,y1),(x1,y1)) if math.hypot(a,b)>288)
            c+=sum(300 for t in taken if x0<t[1] and x1>t[0] and y0<t[3] and y1>t[2])
            for m in range(len(sec)):
                nx,ny=min(max(at[m][0],x0),x1),min(max(at[m][1],y0),y1)
                if math.hypot(nx-at[m][0],ny-at[m][1])<rad[m]+2: c+=200
            if best is None or c<best[0]: best=(c,cx,by,(x0,x1,y0,y1))
        taken.append(best[3]); d=text(s['name'],best[1],best[2],sz); col=TEAM[s['home']] if s['home'] is not None else '#DCE3E7'
        o.append(f'<path d="{d}" fill="#0C1117" stroke="#0C1117" stroke-width="4" stroke-linejoin="round"/><path d="{d}" fill="{col}"/>')
        if best[0]>=200: print('name trouble',name,s['name'],best[0])
    return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="-318 -318 636 636" width="1272" height="1272" fill="none">'+''.join(o)+'</svg>',[pathof(p,10) for p in L]
def small(sec,links):
    at,rad,L=layout(sec,links); o=[]
    for p in L: o.append(f'<path d="{pathof(p,10)}" stroke="#E3EAEE" stroke-opacity=".9" stroke-width="3.4"/>')
    sectors(sec,at,rad,o,False)
    at=np.array(at); rad=np.array(rad); lo=(at-rad[:,None]).min(0)-14; hi=(at+rad[:,None]).max(0)+14
    # one shape for all: 3:2
    c=(lo+hi)/2; w,h=hi-lo; w=max(w,h*1.5); h=w/1.5
    return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{f(c[0]-w/2)} {f(c[1]-h/2)} {f(w)} {f(h)}" width="480" height="320" fill="none">'+''.join(o)+'</svg>'
# The names are drawn as a dark outline and then the letters; the -plain chart goes behind text, so it has none.
NAMES=re.compile(r'<path d="[^"]*" fill="#0C1117" stroke="#0C1117" stroke-width="4" stroke-linejoin="round"/><path d="[^"]*" fill="[^"]*"/>')
def slug(name): return re.sub(r'[^a-z0-9]+','-',re.sub(r"^the |['\u2019]",'',name.lower())).strip('-')
for p in sorted(glob.glob(R+'server/Content/maps/*.yaml')):
    n,sec,links=load(p); k=slug(n); s,routes=big(n,sec,links)
    open(f'{OUT}{k}.svg','w').write(s); open(f'{OUT}{k}-plain.svg','w').write(NAMES.sub('',s)); open(f'{OUT}{k}-small.svg','w').write(small(sec,links))
    print(k,len(sec),'sectors',len(s),'bytes')
    if '--routes' in sys.argv: print(json.dumps(routes))
