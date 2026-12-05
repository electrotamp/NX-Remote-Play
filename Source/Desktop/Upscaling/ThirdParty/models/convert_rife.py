"""Builds the frame interpolation model (rife_v4.25_lite_u8.onnx) from RIFE 4.25 lite (Practical-RIFE, MIT, (c) 2021 hzwer).

Weights: train_log/flownet.pkl from the "4.25.lite" link in https://github.com/hzwer/Practical-RIFE (README: the links are under
the project's MIT licence). The network below is IFNet_HDv3 from that download, with warp() from model/warplayer.py, reproduced so
that the export does not run the download's own code; only inference parts are kept.

The model takes two pictures of any size as bytes, 1x6xHxW uint8 (planar RGB of the earlier picture, then the later one), and the
moment between them, 1x1x1x1 float (0.5 = halfway), and returns the picture at that moment, 1x3xHxW uint8. Inside, the pictures are
padded to a multiple of 128 like Practical-RIFE's inference_video.py and the result is cropped back; the network runs in FP16.
usage: convert_rife.py FLOWNET.pkl OUT.onnx [SCALE] [fp32]   (SCALE 1.0 default, 0.5 = motion at half resolution, padding to 256)
"""
import os
import sys
import torch
import torch.nn as nn
import torch.nn.functional as F
import onnx


def warp(x, flow):
    # backward warp with bilinear sampling, as warplayer.warp (grid built here instead of cached, so any size exports). Always in
    # FP32: DirectML's FP16 grid sampling returned an all-white picture
    dtype = x.dtype
    x, flow = x.float(), flow.float()
    n, _, h, w = flow.shape
    gx = torch.linspace(-1.0, 1.0, w, device=flow.device, dtype=flow.dtype).view(1, 1, 1, w).expand(n, 1, h, w)
    gy = torch.linspace(-1.0, 1.0, h, device=flow.device, dtype=flow.dtype).view(1, 1, h, 1).expand(n, 1, h, w)
    flow = torch.cat([flow[:, 0:1] / ((x.shape[3] - 1.0) / 2.0), flow[:, 1:2] / ((x.shape[2] - 1.0) / 2.0)], 1)
    g = (torch.cat([gx, gy], 1) + flow).permute(0, 2, 3, 1)
    return F.grid_sample(x, g, mode='bilinear', padding_mode='border', align_corners=True).to(dtype)


def conv(i, o, k=3, s=1, p=1, d=1):
    return nn.Sequential(nn.Conv2d(i, o, k, s, p, dilation=d, bias=True), nn.LeakyReLU(0.2, True))


class Head(nn.Module):
    def __init__(self):
        super().__init__()
        self.cnn0 = nn.Conv2d(3, 16, 3, 2, 1)
        self.cnn1 = nn.Conv2d(16, 16, 3, 1, 1)
        self.cnn2 = nn.Conv2d(16, 16, 3, 1, 1)
        self.cnn3 = nn.ConvTranspose2d(16, 4, 4, 2, 1)
        self.relu = nn.LeakyReLU(0.2, True)

    def forward(self, x):
        x = self.relu(self.cnn0(x))
        x = self.relu(self.cnn1(x))
        x = self.relu(self.cnn2(x))
        return self.cnn3(x)


class ResConv(nn.Module):
    def __init__(self, c):
        super().__init__()
        self.conv = nn.Conv2d(c, c, 3, 1, 1)
        self.beta = nn.Parameter(torch.ones((1, c, 1, 1)))
        self.relu = nn.LeakyReLU(0.2, True)

    def forward(self, x):
        return self.relu(self.conv(x) * self.beta + x)


class IFBlock(nn.Module):
    def __init__(self, in_planes, c=64):
        super().__init__()
        self.conv0 = nn.Sequential(conv(in_planes, c // 2, 3, 2, 1), conv(c // 2, c, 3, 2, 1))
        self.convblock = nn.Sequential(*[ResConv(c) for _ in range(8)])
        self.lastconv = nn.Sequential(nn.ConvTranspose2d(c, 4 * 13, 4, 2, 1), nn.PixelShuffle(2))

    def forward(self, x, flow, scale):
        x = F.interpolate(x, scale_factor=1. / scale, mode="bilinear", align_corners=False)
        if flow is not None:
            flow = F.interpolate(flow, scale_factor=1. / scale, mode="bilinear", align_corners=False) * 1. / scale
            x = torch.cat((x, flow), 1)
        feat = self.convblock(self.conv0(x))
        tmp = F.interpolate(self.lastconv(feat), scale_factor=scale, mode="bilinear", align_corners=False)
        return tmp[:, :4] * scale, tmp[:, 4:5], tmp[:, 5:]


class IFNet(nn.Module):
    def __init__(self):
        super().__init__()
        self.block0 = IFBlock(7 + 8, c=192)
        self.block1 = IFBlock(8 + 4 + 8 + 8, c=128)
        self.block2 = IFBlock(8 + 4 + 8 + 8, c=96)
        self.block3 = IFBlock(8 + 4 + 8 + 8, c=64)
        self.block4 = IFBlock(8 + 4 + 8 + 8, c=24)
        self.encode = Head()

    def forward(self, img0, img1, timestep, scale_list=(32, 16, 8, 4, 1)):
        f0, f1 = self.encode(img0), self.encode(img1)
        warped0, warped1 = img0, img1
        flow = mask = feat = None
        blocks = [self.block0, self.block1, self.block2, self.block3, self.block4]
        for i, block in enumerate(blocks):
            if flow is None:
                flow, mask, feat = block(torch.cat((img0, img1, f0, f1, timestep), 1), None, scale_list[i])
            else:
                wf0, wf1 = warp(f0, flow[:, :2]), warp(f1, flow[:, 2:4])
                fd, mask, feat = block(torch.cat((warped0, warped1, wf0, wf1, timestep, mask, feat), 1), flow, scale_list[i])
                flow = flow + fd
            warped0, warped1 = warp(img0, flow[:, :2]), warp(img1, flow[:, 2:4])
        mask = torch.sigmoid(mask)
        return warped0 * mask + warped1 * (1 - mask)


class Bytes(nn.Module):
    def __init__(self, net, scale=1.0, dtype=torch.float16):
        super().__init__()
        self.net = net
        self.dtype = dtype
        # Practical-RIFE's --scale: 0.5 works out the motion at half resolution (its advice for 4K), cheaper at any size
        self.scale_list = tuple(s / scale for s in (32, 16, 8, 4, 1))
        self.pad_step = max(128, int(128 / scale))   # as inference_video.py

    def forward(self, pair, moment):
        h, w = pair.shape[2], pair.shape[3]
        step = self.pad_step
        ph, pw = (h + step - 1) // step * step, (w + step - 1) // step * step
        x = F.pad(pair.to(self.dtype) * (1.0 / 255.0), (0, pw - w, 0, ph - h))
        t = moment.to(self.dtype).expand(x.shape[0], 1, ph, pw)
        y = self.net(x[:, :3], x[:, 3:6], t, self.scale_list)[:, :, :h, :w]
        return (y.clamp(0, 1) * 255.0 + 0.5).to(torch.uint8)


if __name__ == '__main__':
    weights, out = sys.argv[1], sys.argv[2]
    scale = float(sys.argv[3]) if len(sys.argv) > 3 else 1.0
    fp32 = len(sys.argv) > 4 and sys.argv[4] == 'fp32'   # the whole network in FP32 (slower; FP16 with FP32 warps is the default)
    net = IFNet()
    state = torch.load(weights, map_location='cpu')
    state = {k.replace('module.', ''): v for k, v in state.items()}
    missing, unexpected = net.load_state_dict(state, strict=False)
    if missing:
        raise SystemExit('weights do not fit the network: missing ' + ', '.join(missing))
    model = Bytes((net if fp32 else net.half()).cuda().eval(), scale, torch.float32 if fp32 else torch.float16).eval()
    pair = torch.randint(0, 255, (1, 6, 720, 1280), dtype=torch.uint8, device='cuda')
    moment = torch.full((1, 1, 1, 1), 0.5, device='cuda')
    torch.onnx.export(model, (pair, moment), out, input_names=['pair', 'moment'], output_names=['output'], opset_version=17,
                      dynamic_axes={'pair': {2: 'height', 3: 'width'}, 'output': {2: 'height', 3: 'width'}}, dynamo=False)
    onnx.save(onnx.load(out), out)
    if os.path.exists(out + '.data'):
        os.remove(out + '.data')
    print('exported', out, 'unused weights:', len(unexpected))
