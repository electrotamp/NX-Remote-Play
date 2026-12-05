"""Builds rife_v4.25_lite_motion.onnx from rife_v4.25_lite_u8.onnx (convert_rife.py) without the RIFE weights or PyTorch.

RIFE 4.25 lite ends with warp(picture0, flow0) * mask + warp(picture1, flow1) * (1 - mask): no refinement after the warps. This
keeps the network up to its final motion and mask and returns those instead of the picture, so the app can work the motion out on a
small copy of the two pictures and do the warps and the blend on the full-size pictures itself (shader rife_merge.glsl).

Output 'motion', 1x5xHxW FP16 at the input's size: planes 0-1 the motion from the in-between picture into the earlier picture
(x, y in pixels), 2-3 the same into the later picture, 4 the earlier picture's weight (0..1).
usage: make_rife_motion.py rife_v4.25_lite_u8.onnx OUT.onnx
(the app no longer ships rife_v4.25_lite_u8.onnx; the copy used is kept in Output/Builds/0342-desktop-interpolation-menu-resolution-20261121/retired-models)
"""
import sys
import onnx
from onnx import helper, TensorProto

FLOW0 = '/net/Cast_84_output_0'     # the final motion into the earlier picture, 1x2xHxW FP32, used by the last warp of it
FLOW1 = '/net/Cast_92_output_0'     # the same for the later picture
MASK = '/net/Sigmoid_output_0'      # sigmoid(mask), FP16, the blend weight of the earlier picture
CROP_IN, CROP_OUT = '/Slice_3', '/Slice_4_output_0'   # the crop of the padded result back to the input's size


def main(src, out):
    m = onnx.load(src)
    g = m.graph
    nodes = list(g.node)
    names = {n.name: n for n in nodes}
    produced = {o for n in nodes for o in n.output}
    for tensor in (FLOW0, FLOW1, MASK, CROP_OUT):
        if tensor not in produced:
            raise SystemExit('not the expected RIFE export: no ' + tensor)
    nodes.append(helper.make_node('Concat', [FLOW0, FLOW1], ['motion_flow'], axis=1, name='motion_flow'))
    nodes.append(helper.make_node('Cast', ['motion_flow'], ['motion_flow16'], to=TensorProto.FLOAT16, name='motion_flow16'))
    nodes.append(helper.make_node('Concat', ['motion_flow16', MASK], ['motion_padded'], axis=1, name='motion_concat'))
    crop = names[CROP_IN]
    crop.input[0] = 'motion_padded'
    nodes.append(helper.make_node('Identity', [CROP_OUT], ['motion'], name='motion_out'))

    # keep only what the new output needs
    producer = {o: n for n in nodes for o in n.output}
    keep, todo = set(), ['motion']
    while todo:
        t = todo.pop()
        n = producer.get(t)
        if n is None or id(n) in keep:
            continue
        keep.add(id(n))
        todo.extend(i for i in n.input if i)
    # in an order where every input is made before it is used (the new nodes were appended after the crop that reads them)
    ready = {i.name for i in g.input} | {i.name for i in g.initializer} | {''}
    pending, ordered = [n for n in nodes if id(n) in keep], []
    while pending:
        rest = []
        for n in pending:
            if all(i in ready for i in n.input):
                ordered.append(n)
                ready.update(n.output)
            else:
                rest.append(n)
        if len(rest) == len(pending):
            raise SystemExit('cannot order the graph')
        pending = rest
    del g.node[:]
    g.node.extend(ordered)
    used = {i for n in g.node for i in n.input}
    kept_init = [i for i in g.initializer if i.name in used]
    del g.initializer[:]
    g.initializer.extend(kept_init)
    del g.output[:]
    g.output.append(helper.make_tensor_value_info('motion', TensorProto.FLOAT16, [1, 5, 'height', 'width']))
    del g.value_info[:]
    onnx.checker.check_model(m)
    onnx.save(m, out)
    print('wrote', out, len(g.node), 'nodes')


if __name__ == '__main__':
    main(sys.argv[1], sys.argv[2])
