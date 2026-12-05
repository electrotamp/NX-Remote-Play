# Distils a small SRVGGNetCompact (the student) from Real-ESRGAN's realesr-animevideov3 (the teacher, BSD-3) on crops of recorded
# gameplay (distill_game_prep_frames.py). The student is given the picture as the stream delivers it (clean, or H.264 at a low or a
# high bit rate) and learns the teacher's answer for the CLEAN picture, so it removes compression damage while it enlarges.
# A share of the batches comes from the film frames of the first training run (distill_prep_frames.py), with JPEG damage as before.
# usage: distill_game_train_student.py FEAT CONVS ITERS OUT.pt [INIT.pt]
import os, sys, time, random
import numpy as np, cv2, torch, torch.nn.functional as F
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from convert_models import SRVGGNetCompact, load_state

feat, convs, iters, out = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
init = sys.argv[5] if len(sys.argv) > 5 else None
scratch = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'training-scratch')
dev = 'cuda'
torch.manual_seed(1); random.seed(1); np.random.seed(1)

game = {k: np.load(f'{scratch}/game_{k}.npy', mmap_mode='r') for k in ('clean', 'low', 'high')}
labels = open(f'{scratch}/game_labels.txt').read().split('\n')
film = np.load(f'{scratch}/frames720.npy', mmap_mode='r')
N = len(game['clean'])
val_ids = [i for i in range(N) if i % 10 == 5]
train_ids = [i for i in range(N) if i % 10 != 5]
# every game is drawn equally often, however long its recording is
by_game = {}
for i in train_ids: by_game.setdefault(labels[i], []).append(i)
names = sorted(by_game)
print('game frames', N, {n: len(by_game[n]) for n in names}, 'val', len(val_ids), 'film frames', len(film), flush=True)

teacher = SRVGGNetCompact(64, 16, 4)
teacher.load_state_dict(load_state(f'{scratch}/weights/realesr-animevideov3.pth'), strict=True)
teacher = teacher.half().to(dev).eval()
for p in teacher.parameters(): p.requires_grad_(False)
def teach(x):   # the network enlarges 4x; a 2x2 average makes it the 2x picture the app shows
    with torch.no_grad():
        return F.avg_pool2d(teacher(x), 2).float()

student = SRVGGNetCompact(feat, convs, 2)
if init: student.load_state_dict(torch.load(init, map_location='cpu'), strict=True)
student = student.to(dev)
print('student parameters', sum(p.numel() for p in student.parameters()), 'start', init or 'random', flush=True)
opt = torch.optim.AdamW(student.parameters(), lr=2e-4, weight_decay=0)
sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, iters, eta_min=1e-6)

def place(size):
    return random.randint(0, 720 - size), random.randint(0, 1280 - size)

def game_pair(idx, size, kind=None):
    for _ in range(8):
        y, x = place(size)
        clean = np.array(game['clean'][idx, y:y + size, x:x + size])
        if clean.std() > 8 or random.random() < 0.2: break   # prefer crops with detail
    kind = kind or random.choices(('clean', 'low', 'high'), (0.2, 0.4, 0.4))[0]
    seen = clean if kind == 'clean' else np.array(game[kind][idx, y:y + size, x:x + size])
    return seen, clean

def film_pair(size):
    f = film[random.randrange(len(film))]
    for _ in range(8):
        y, x = place(size)
        clean = np.array(f[y:y + size, x:x + size])
        if clean.std() > 8 or random.random() < 0.2: break
    seen = clean
    if random.random() < 0.6:
        ok, enc = cv2.imencode('.jpg', clean[:, :, ::-1], [cv2.IMWRITE_JPEG_QUALITY, random.randint(55, 92)])
        seen = cv2.imdecode(enc, cv2.IMREAD_COLOR)[:, :, ::-1]
    return seen, clean

def tensor(pictures):
    return torch.from_numpy(np.stack(pictures)).to(dev).permute(0, 3, 1, 2).half() / 255.0

def batch(n, size, film_share=0.2):
    seen, clean = [], []
    for _ in range(n):
        s, c = film_pair(size) if random.random() < film_share else game_pair(random.choice(by_game[random.choice(names)]), size)
        if random.random() < 0.5: s, c = s[:, ::-1], c[:, ::-1]
        if random.random() < 0.5: s, c = s[::-1], c[::-1]
        seen.append(np.ascontiguousarray(s)); clean.append(np.ascontiguousarray(c))
    return tensor(seen), tensor(clean)

def grad(t):
    return t[:, :, :, 1:] - t[:, :, :, :-1], t[:, :, 1:, :] - t[:, :, :-1, :]

def psnr(a, b): return float(10 * torch.log10(1 / F.mse_loss(a.clamp(0, 1), b.clamp(0, 1))))

# held-out game frames, one fixed set per kind of input
val = {}
for kind in ('clean', 'low', 'high'):
    pairs = [game_pair(val_ids[(i * 7) % len(val_ids)], 192, kind) for i in range(16)]
    seen, clean = tensor([np.ascontiguousarray(p[0]) for p in pairs]), tensor([np.ascontiguousarray(p[1]) for p in pairs])
    target = teach(clean)
    val[kind] = (seen, target, psnr(F.interpolate(seen.float(), scale_factor=2, mode='bilinear', align_corners=False), target))
print('bilinear baseline PSNR against the teacher: ' + ', '.join(f'{k} {v[2]:.2f} dB' for k, v in val.items()), flush=True)

scaler = torch.amp.GradScaler()
start = time.time()
for it in range(1, iters + 1):
    x, clean = batch(32, 96)
    y = teach(clean)
    with torch.autocast('cuda', dtype=torch.float16):
        p = student(x.float())
    p = p.float()
    gx, gy = grad(p); tx, ty = grad(y)
    loss = F.l1_loss(p, y) + 0.5 * (F.l1_loss(gx, tx) + F.l1_loss(gy, ty))
    opt.zero_grad(set_to_none=True)
    scaler.scale(loss).backward()
    scaler.step(opt); scaler.update(); sched.step()
    if it % 500 == 0 or it == iters:
        student.eval()
        with torch.no_grad(), torch.autocast('cuda', dtype=torch.float16):
            scores = ', '.join(f'{k} {psnr(student(v[0].float()).float(), v[1]):.2f}' for k, v in val.items())
        student.train()
        print(f'iter {it}/{iters} loss {loss.item():.4f} val PSNR vs teacher: {scores} dB  {time.time() - start:.0f}s', flush=True)
        torch.save(student.state_dict(), out)
torch.save(student.state_dict(), out)
print('saved', out)
