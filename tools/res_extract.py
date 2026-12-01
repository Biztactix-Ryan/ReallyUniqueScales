"""Walk the CF577 RES image: a run of BMPs (56-byte V3 header, RGB565 bitfields) . Rows are stored top-down and unpadded. Usage: res_extract.py <RES.bin>; writes res/sheet.png."""
import struct,sys,re,collections
from PIL import Image
d=open(sys.argv[1],'rb').read()
def decode(o):
    size,_,doff,hs,w,h,pl,bpp,comp=struct.unpack_from('<IIIIiiHHI',d,o+2)
    stride=w*2;H=abs(h)  # rows are NOT padded to 4 bytes, unlike a real BMP
    im=Image.frombuffer('RGB',(w,H),b''.join(bytes(((v>>11)<<3,((v>>5)&63)<<2,(v&31)<<3)) for (v,) in struct.iter_unpack('<H',b''.join(d[o+doff+r*stride:o+doff+r*stride+w*2] for r in range(H)))),'raw','RGB',0,1)
    return size,w,H,bpp,im
hits=[m.start()-10 for m in re.finditer(rb'\x46\x00\x00\x00\x38\x00\x00\x00',d)]
print(len(hits),'bitmap headers; magics',collections.Counter(d[o:o+2].hex() for o in hits).most_common(8))
tot=0;items=[]
for o in hits:
    try: s,w,h,bpp,im=decode(o)
    except Exception as e: print('skip',hex(o),d[o:o+34].hex(),e); continue
    tot+=s;items.append((o,w,h,im))
print('bytes covered',tot,'of',len(d),'; bpp16 only:',all(struct.unpack_from('<H',d,o+0x1c)[0]==16 for o in hits))
print('sizes',collections.Counter((w,h) for o,w,h,im in items).most_common(10))
print('gaps between consecutive',collections.Counter((hits[i+1]-hits[i]-struct.unpack_from('<I',d,hits[i]+2)[0]) for i in range(len(hits)-1)).most_common(5))
print('first/last offsets',hex(hits[0]),hex(hits[1]),hex(hits[-1]),'bpp',collections.Counter(struct.unpack_from('<H',d,o+0x1c)[0] for o in hits))
W=1500;x=y=rowh=0;sheet=Image.new('RGB',(W,3000),(60,0,60))
for o,w,h,im in items[::max(1,len(items)//110)]:
    if im.width>300: im=im.copy();im.thumbnail((300,300))
    if x+im.width>W:x=0;y+=rowh+3;rowh=0
    if y+im.height>3000:break
    sheet.paste(im,(x,y));x+=im.width+3;rowh=max(rowh,im.height)
sheet.crop((0,0,W,y+rowh)).save('res/sheet.png')
