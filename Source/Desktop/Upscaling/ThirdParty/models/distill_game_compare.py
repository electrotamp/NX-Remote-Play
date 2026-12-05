# Side-by-side crops of held-out game frames for judging the distilled networks by eye, and PSNR against the teacher per game.
# Columns: plain smoothing of the stream picture | each student given on the command line | the teacher on the clean picture.
# usage: distill_game_compare.py OUT.png KIND NAME=FEATxCONVS:WEIGHTS.pt [...]     KIND = clean, low or high (what the students see)
import os, sys
import numpy as np, cv2, torch, torch.nn.functional as F
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from convert_models import SRVGGNetCompact, load_state

out, kind = sys.argv[1], sys.argv[2]
scratch = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'training-scratch')
dev = 'cuda'
clean = np.load(f'{scratch}/game_clean.npy', mmap_mode='r')
seen = clean if kind == 'clean' else np.load(f'{scratch}/game_{kind}.npy', mmap_mode='r')
labels = open(f'{scratch}/game_labels.txt').read().split('\n')
val = [i for i in range(len(clean)) if i % 10 == 5]

teacher = SRVGGNetCompact(64, 16, 4)
teacher.load_state_dict(load_state(f'{scratch}/weights/realesr-animevideov3.pth'), strict=True)
teacher = teacher.half().to(dev).eval()
students = []
for spec in sys.argv[3:]:
    name, rest = spec.split('=', 1)
    shape, weights = rest.split(':', 1)
    feat, convs = (int(v) for v in shape.split('x'))
    net = SRVGGNetCompact(feat, convs, 2)
    net.load_state_dict(torch.load(weights, map_location='cpu'), strict=True)
    students.append((name, net.half().to(dev).eval()))

def tensor(a):
    return torch.from_numpy(np.ascontiguousarray(a)).to(dev).permute(2, 0, 1)[None].half() / 255.0

def picture(t):
    return (t[0].float().clamp(0, 1).permute(1, 2, 0).cpu().numpy() * 255 + 0.5).astype(np.uint8)

def psnr(a, b):
    return float(10 * torch.log10(1 / F.mse_loss(a.float().clamp(0, 1), b.float().clamp(0, 1))))

games = sorted(set(labels))
scores = {g: {n: [] for n in ['smoothing'] + [s[0] for s in students]} for g in games}
rows = []
with torch.no_grad():
    for g in games:
        ids = [i for i in val if labels[i] == g]
        for k, i in enumerate(ids):
            x = tensor(seen[i])
            target = F.avg_pool2d(teacher(tensor(clean[i])), 2)
            plain = F.interpolate(x.float(), scale_factor=2, mode='bilinear', align_corners=False)
            results = [(n, net(x)) for n, net in students]
            scores[g]['smoothing'].append(psnr(plain, target))
            for n, r in results: scores[g][n].append(psnr(r, target))
            if k in (len(ids) // 4, 3 * len(ids) // 4):   # two frames per game go into the picture
                # the most detailed 320x200 window of the stream picture (shown at twice the size)
                gray = cv2.cvtColor(np.ascontiguousarray(clean[i]), cv2.COLOR_RGB2GRAY).astype(np.float32)
                detail = cv2.blur(np.abs(cv2.Laplacian(gray, cv2.CV_32F)), (320, 200))
                cy, cx = np.unravel_index(np.argmax(detail[100:-100, 160:-160]), detail[100:-100, 160:-160].shape)
                y0, x0 = cy * 2, cx * 2
                cells = [picture(t)[y0:y0 + 400, x0:x0 + 640] for t in [plain] + [r for _, r in results] + [target]]
                rows.append(np.concatenate(cells, axis=1))
names = ['smoothing'] + [s[0] for s in students] + ['teacher (clean)']
sheet = np.ascontiguousarray(np.concatenate(rows, axis=0))
for c, n in enumerate(names):
    cv2.putText(sheet, n, (c * 640 + 8, 24), cv2.FONT_HERSHEY_SIMPLEX, 0.7, (255, 255, 0), 2)
cv2.imwrite(out, sheet[:, :, ::-1])
print('students see:', kind)
for g in games:
    print(g, len(scores[g]['smoothing']), 'frames:', ', '.join(f'{n} {np.mean(v):.2f} dB' for n, v in scores[g].items()))
print('saved', out, sheet.shape)
