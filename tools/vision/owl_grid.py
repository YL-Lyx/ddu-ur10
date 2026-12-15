"""OWLv2 for any picture shape: drops the padding patches instead of running them.

The Xenova export of OWLv2 base patch16 takes 960 x 960 pixels (60 x 60 patches): a 540 x 960 portrait phone picture
padded to a square is 44 % grey padding, and every padding patch runs through all twelve transformer layers. This
rewrites the graph so the patch grid follows the input: pixel_values [1, 3, 16*h, 16*w] with h, w <= 60, the picture
top-left as before. Each patch keeps the position embedding and box bias it had in the 60 x 60 grid (row r, column c ->
index r*60 + c), so boxes stay normalised to the 960 x 960 square, exactly as the original's outputs; only the
attention no longer sees the padding patches.

Changed nodes (found by inspecting the export):
  position_embedding/Constant (1, 3601)  -> [0] + 1 + (r*60 + c) for the grid
  /Constant_4, /Constant_7 [1, 3600, 768] -> [1, h*w, 768]   (broadcast of the class token)
  /Constant_14, /Constant_15 [60]         -> [h], [w]        (image_embeds reshape)
  /Constant_22 [3600, 2]                  -> [h*w, 2]        (box size bias shape)
  /Constant_26 (3600, 2) box coord bias   -> rows r*60 + c
  /Mul_2 = w * w (features to [B, w*w, 768]) -> h * w
  /Cast_2 <- grid width (box size bias 1/w)  -> 60

Usage (with onnx 1.23+): python -I tools/vision/owl_grid.py <owlv2-base/1/model_fp16.onnx> <owlv2-base/2/model_fp16.onnx>
"""
import sys

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

GRID = 60


def main(src, dst):
    m = onnx.load(src)
    g = m.graph
    nodes = list(g.node)
    by_out = {o: n for n in nodes for o in n.output}

    conv = next(n for n in nodes if n.op_type == "Conv" and "patch_embedding" in n.name)
    new = []

    def const(name, value):
        t = numpy_helper.from_array(np.array(value, dtype=np.int64), name)
        new.append(helper.make_node("Constant", [], [name], value=t))
        return name

    def node(op, inputs, name, **attrs):
        new.append(helper.make_node(op, inputs, [name], name=name, **attrs))
        return name

    # h, w of the patch grid from the patch embedding's output [B, 768, h, w]
    shape = node("Shape", [conv.output[0]], "grid/shape")
    h1 = node("Slice", [shape, const("grid/c2", [2]), const("grid/c3", [3])], "grid/h1")   # [h]
    w1 = node("Slice", [shape, const("grid/c3b", [3]), const("grid/c4", [4])], "grid/w1")  # [w]
    n1 = node("Mul", [h1, w1], "grid/n1")                                                     # [h*w]
    h0 = node("Squeeze", [h1, const("grid/ax0", [0])], "grid/h0")
    w0 = node("Squeeze", [w1, const("grid/ax0b", [0])], "grid/w0")
    zero, one = const("grid/zero", 0), const("grid/one", 1)
    rows = node("Range", [zero, h0, one], "grid/rows")
    cols = node("Range", [zero, w0, one], "grid/cols")
    r60 = node("Mul", [node("Unsqueeze", [rows, const("grid/ax1", [1])], "grid/rows_col"), const("grid/sixty", GRID)], "grid/r60")
    idx2 = node("Add", [r60, node("Unsqueeze", [cols, const("grid/ax0c", [0])], "grid/cols_row")], "grid/idx2")
    flat = node("Reshape", [idx2, const("grid/minus1", [-1])], "grid/flat")                   # [h*w]: r*60 + c

    # position ids: the class token (0), then 1 + r*60 + c
    pos = node("Concat", [const("grid/cls", [0]), node("Add", [flat, one], "grid/flat1")], "grid/pos", axis=0)
    pos2 = node("Unsqueeze", [pos, const("grid/ax0d", [0])], "grid/pos2")                    # (1, h*w + 1)

    shape_tokens = node("Concat", [const("grid/b1", [1]), n1, const("grid/d768", [768])], "grid/shape_tokens", axis=0)
    shape_bias = node("Concat", [n1, const("grid/two", [2])], "grid/shape_bias", axis=0)

    def replace_input(old, newname):
        count = 0
        for n in nodes:
            for i, x in enumerate(n.input):
                if x == old:
                    n.input[i] = newname
                    count += 1
        if count == 0:
            raise RuntimeError("no consumer of " + old)

    def drop_producer(name):
        n = by_out[name]
        if n.op_type != "Constant":
            raise RuntimeError(name + " is not a Constant")
        nodes.remove(n)

    pos_const = "/owlv2/vision_model/embeddings/position_embedding/Constant_output_0"
    replace_input(pos_const, pos2)
    drop_producer(pos_const)
    for old in ("/Constant_4_output_0", "/Constant_7_output_0"):
        v = numpy_helper.to_array(by_out[old].attribute[0].t).tolist()
        assert v == [1, 3600, 768], (old, v)
        replace_input(old, shape_tokens)
        drop_producer(old)
    for old, newname in (("/Constant_14_output_0", h1), ("/Constant_15_output_0", w1)):
        assert numpy_helper.to_array(by_out[old].attribute[0].t).tolist() == [GRID], old
        replace_input(old, newname)
        drop_producer(old)
    assert numpy_helper.to_array(by_out["/Constant_22_output_0"].attribute[0].t).tolist() == [3600, 2]
    replace_input("/Constant_22_output_0", shape_bias)
    drop_producer("/Constant_22_output_0")
    coords = by_out["/Constant_26_output_0"]
    nodes.remove(coords)
    coords.output[0] = "grid/coords_full"
    new.append(coords)
    node("Gather", ["grid/coords_full", flat], "/Constant_26_output_0", axis=0)

    # the class head flattens the features to [B, w*w, 768] (HF assumes a square grid): h*w
    mul2 = by_out["/Mul_2_output_0"]
    assert list(mul2.input) == ["/Gather_3_output_0"] * 2, list(mul2.input)
    mul2.input[0], mul2.input[1] = h0, w0
    # the box size bias is 1 / (grid width): it stays 1 / 60, so boxes stay relative to the 960 x 960 square
    cast2 = by_out["/Cast_2_output_0"]
    assert list(cast2.input) == ["/Gather_3_output_0"], list(cast2.input)
    cast2.input[0] = "grid/sixty"

    del g.node[:]
    g.node.extend(topological(new + nodes, {i.name for i in g.input} | {i.name for i in g.initializer}))
    # shapes that named 3600 / 60 are now symbolic
    del g.value_info[:]
    outs = {o.name: o for o in g.output}

    def symbolic(name, index, label):
        d = outs[name].type.tensor_type.shape.dim[index]
        d.ClearField("dim_value")
        d.dim_param = label

    symbolic("logits", 1, "patches")
    symbolic("pred_boxes", 1, "patches")
    symbolic("image_embeds", 1, "grid_h")
    symbolic("image_embeds", 2, "grid_w")
    onnx.checker.check_model(m)
    onnx.save(m, dst)
    print("saved", dst)


def topological(nodes, available):
    """Nodes in an order where every input is made before it is used (Kahn), stable for the rest."""
    from collections import defaultdict, deque
    waiting = {}
    users = defaultdict(list)
    ready = deque()
    have = set(available) | {""}
    for k, n in enumerate(nodes):
        missing = {x for x in n.input if x not in have}
        # inputs made by other nodes are waited for; anything else must already exist
        waiting[k] = missing
        for x in missing:
            users[x].append(k)
        if not missing:
            ready.append(k)
    order = []
    while ready:
        k = ready.popleft()
        order.append(nodes[k])
        for o in nodes[k].output:
            for u in users.pop(o, []):
                waiting[u].discard(o)
                if not waiting[u]:
                    ready.append(u)
    if len(order) != len(nodes):
        raise RuntimeError(f"cycle or missing input: {len(nodes) - len(order)} nodes left")
    return order


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
