# Distils a small SRVGGNetCompact (the student) from a larger one (the teacher, 2xNomosUni_compact_multijpg_ldl, CC BY 4.0, Philip Hofmann)
# on crops of 720p frames from Blender Foundation films (CC BY 3.0). usage: train_student.py FEAT CONVS ITERS OUT.pt
import os, sys, time, math, random
import numpy as np, cv2, torch, torch.nn as nn, torch.nn.functional as F
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from convert_models import SRVGGNetCompact, load_state

feat, convs, iters, out = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), sys.argv[4]
dev = 'cuda'
torch.manual_seed(1); random.seed(1); np.random.seed(1)
frames = np.load(os.path.join(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'training-scratch'), 'frames720.npy'), mmap_mode='r')
N = len(frames)
val_ids = [i for i in range(N) if i % 10 == 5]
train_ids = [i for i in range(N) if i % 10 != 5]
print('frames', N, 'train', len(train_ids), 'val', len(val_ids), flush=True)

teacher = SRVGGNetCompact(64, 16, 2)
teacher.load_state_dict(load_state('2xNomosUni_compact_multijpg_ldl.safetensors'), strict=True)
teacher = teacher.half().to(dev).eval()
for p in teacher.parameters(): p.requires_grad_(False)
student = SRVGGNetCompact(feat, convs, 2).to(dev)
print('student parameters', sum(p.numel() for p in student.parameters()))
opt = torch.optim.AdamW(student.parameters(), lr=2e-4, weight_decay=0)
sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, iters, eta_min=1e-6)

def crop(idx, size, jpeg_prob):
    f = frames[idx]
    for _ in range(8):
        y = random.randint(0, 720 - size); x = random.randint(0, 1280 - size)
        c = np.array(f[y:y + size, x:x + size])
        if c.std() > 8 or random.random() < 0.2: break   # prefer crops with detail
    if random.random() < jpeg_prob:
        ok, enc = cv2.imencode('.jpg', c[:, :, ::-1], [cv2.IMWRITE_JPEG_QUALITY, random.randint(55, 92)])
        c = cv2.imdecode(enc, cv2.IMREAD_COLOR)[:, :, ::-1]
    if random.random() < 0.5: c = c[:, ::-1]
    if random.random() < 0.5: c = c[::-1]
    return np.ascontiguousarray(c)

def batch(ids, n, size, jpeg_prob=0.6):
    x = np.stack([crop(random.choice(ids), size, jpeg_prob) for _ in range(n)])
    return torch.from_numpy(x).to(dev).permute(0, 3, 1, 2).half() / 255.0

def grad(t):
    return t[:, :, :, 1:] - t[:, :, :, :-1], t[:, :, 1:, :] - t[:, :, :-1, :]

val_x = batch(val_ids, 16, 192, jpeg_prob=0.5)
with torch.no_grad():
    val_y = teacher(val_x).float()
def psnr(a, b): return float(10 * torch.log10(1 / F.mse_loss(a.clamp(0, 1), b.clamp(0, 1))))
base = psnr(F.interpolate(val_x.float(), scale_factor=2, mode='bilinear', align_corners=False), val_y)
print(f'bilinear baseline PSNR against the teacher: {base:.2f} dB', flush=True)

scaler = torch.amp.GradScaler()
start = time.time()
for it in range(1, iters + 1):
    x = batch(train_ids, 32, 96)
    with torch.no_grad():
        y = teacher(x).float()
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
            vp = psnr(student(val_x.float()).float(), val_y)
        student.train()
        print(f'iter {it}/{iters} loss {loss.item():.4f} val PSNR vs teacher {vp:.2f} dB (bilinear {base:.2f})  {time.time() - start:.0f}s', flush=True)
torch.save(student.state_dict(), out)
print('saved', out)
