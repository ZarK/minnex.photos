"""Reference text reading with PP-OCRv6 in ONNX Runtime, for the sidecar's text reader tests.

A port of the PaddleX OCR pipeline (general text) with OpenCV for contours, minimum-area
rectangles, polygon fills and warps:

- detection: DetResizeForTest (limit_type min, limit_side_len 64, max_side_limit 4000),
  NormalizeImage, DBPostProcess (quad boxes, fast score, thresh 0.3, box_thresh 0.6, unclip 1.5);
  the unclip is the rectangle unclip, the minimum-area rectangle of the box's corners truncated to
  whole pixels (as pyclipper takes them) grown by the unclip distance on every side; rectangle
  corners are rounded to 1/1024 pixel so rounding noise never moves a box by a pixel;
- reading order, minimum-area-rectangle crops with a cubic perspective warp, a quarter turn for
  crops 1.5 times taller than wide;
- the text-line orientation classifier (160 x 80, red, green, blue, ImageNet normalisation);
- recognition of each line alone: 48 px high, zero-padded to the next of 320, 480 .. 3200 px, CTC
  greedy decoding with the dictionary of the recognizer's inference.yml;
- a line the classifier takes for upside down, or that reads below 0.9, is read turned by half a
  turn too, and the turned reading is kept when it scores higher (by 0.1 for a level line that the
  classifier takes for upright).

Only numpy, OpenCV and ONNX Runtime are needed; nothing of this runs in the product.
"""
import json
import math
import os
import re

import cv2
import numpy as np
import onnxruntime as ort

DET_MEAN = [0.485, 0.456, 0.406]
DET_STD = [0.229, 0.224, 0.225]


def read_dictionary(path):
    lines = open(path, encoding="utf-8").read().split("\n")
    start = next(i for i, line in enumerate(lines) if line.strip() == "character_dict:")
    chars = []
    for line in lines[start + 1:]:
        match = re.match(r"^\s*- (.*)$", line)
        if not match:
            break
        value = match.group(1)
        if len(value) >= 2 and value[0] == "'" and value[-1] == "'":
            value = value[1:-1].replace("''", "'")
        elif len(value) >= 2 and value[0] == '"' and value[-1] == '"':
            value = json.loads(value)
        chars.append(value)
    return chars


def session(path, device):
    options = ort.SessionOptions()
    options.log_severity_level = 3
    providers = ["DmlExecutionProvider", "CPUExecutionProvider"] if device == "dml" else ["CPUExecutionProvider"]
    if device == "cpu1":
        options.intra_op_num_threads = 1
    return ort.InferenceSession(path, options, providers=providers)


# ---------------------------------------------------------------- detection

def det_resize(img, limit_side_len=64, limit_type="min", max_side_limit=4000):
    src_h, src_w = img.shape[:2]
    if src_h + src_w < 64:
        padded = np.zeros((max(32, src_h), max(32, src_w), img.shape[2]), np.uint8)
        padded[:src_h, :src_w, :] = img
        img = padded
    h, w = img.shape[:2]
    if limit_type == "max":
        ratio = (float(limit_side_len) / (h if h > w else w)) if max(h, w) > limit_side_len else 1.0
    elif limit_type == "min":
        ratio = (float(limit_side_len) / (h if h < w else w)) if min(h, w) < limit_side_len else 1.0
    else:
        ratio = float(limit_side_len) / max(h, w)
    resize_h = int(h * ratio)
    resize_w = int(w * ratio)
    if max(resize_h, resize_w) > max_side_limit:
        ratio = float(max_side_limit) / max(resize_h, resize_w)
        resize_h, resize_w = int(resize_h * ratio), int(resize_w * ratio)
    resize_h = max(int(round(resize_h / 32) * 32), 32)
    resize_w = max(int(round(resize_w / 32) * 32), 32)
    if resize_h == h and resize_w == w:
        return img, (src_h, src_w, 1.0, 1.0)
    img = cv2.resize(img, (int(resize_w), int(resize_h)))
    return img, (src_h, src_w, resize_h / float(h), resize_w / float(w))


def normalize(img, mean, std, scale=1.0 / 255.0):
    alpha = [scale / std[i] for i in range(3)]
    beta = [-mean[i] / std[i] for i in range(3)]
    planes = list(cv2.split(img))
    for c in range(3):
        planes[c] = planes[c].astype(np.float32)
        planes[c] *= alpha[c]
        planes[c] += beta[c]
    return cv2.merge(planes)


def snap(values):
    """Coordinates rounded to 1/1024 pixel, so rounding noise never moves a box across a whole pixel."""
    return np.round(np.asarray(values, dtype=np.float64) * 1024) / 1024


def get_mini_boxes(contour):
    bounding_box = cv2.minAreaRect(contour)
    points = sorted(list(snap(cv2.boxPoints(bounding_box)).astype(np.float32)), key=lambda x: x[0])
    if points[1][1] > points[0][1]:
        index_1, index_4 = 0, 1
    else:
        index_1, index_4 = 1, 0
    if points[3][1] > points[2][1]:
        index_2, index_3 = 2, 3
    else:
        index_2, index_3 = 3, 2
    box = [points[index_1], points[index_2], points[index_3], points[index_4]]
    return box, float(snap(min(bounding_box[1])))


def box_score_fast(bitmap, _box):
    h, w = bitmap.shape[:2]
    box = _box.copy()
    xmin = max(0, min(math.floor(box[:, 0].min()), w - 1))
    xmax = max(0, min(math.ceil(box[:, 0].max()), w - 1))
    ymin = max(0, min(math.floor(box[:, 1].min()), h - 1))
    ymax = max(0, min(math.ceil(box[:, 1].max()), h - 1))
    mask = np.zeros((ymax - ymin + 1, xmax - xmin + 1), dtype=np.uint8)
    box[:, 0] = box[:, 0] - xmin
    box[:, 1] = box[:, 1] - ymin
    cv2.fillPoly(mask, box.reshape(1, -1, 2).astype(np.int32), 1)
    return cv2.mean(bitmap[ymin: ymax + 1, xmin: xmax + 1], mask)[0]


def unclip(box, unclip_ratio):
    """The rectangle unclip: the minimum-area rectangle of the box's corners truncated to whole pixels
    (as the offset library takes them), grown by area x ratio / perimeter on every side."""
    area = cv2.contourArea(box)
    length = cv2.arcLength(box, True)
    distance = area * unclip_ratio / length
    corners = np.trunc(np.asarray(box, dtype=np.float64)).reshape(-1, 2).astype(np.float32)
    (cx, cy), (w, h), angle = cv2.minAreaRect(corners)
    return snap(cv2.boxPoints(((cx, cy), (w + 2 * distance, h + 2 * distance), angle))).astype(np.float32)


def db_postprocess(pred, shape, thresh, box_thresh, unclip_ratio, max_candidates=3000, min_size=3):
    src_h, src_w, _, _ = shape
    segmentation = pred > thresh
    bitmap = segmentation
    height, width = bitmap.shape
    dest_width, dest_height = src_w, src_h
    width_scale = dest_width / width
    height_scale = dest_height / height
    outs = cv2.findContours((bitmap * 255).astype(np.uint8), cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
    contours = outs[1] if len(outs) == 3 else outs[0]
    num_contours = min(len(contours), max_candidates)
    boxes, scores = [], []
    for index in range(num_contours):
        contour = contours[index]
        points, sside = get_mini_boxes(contour)
        if sside < min_size:
            continue
        points = np.array(points)
        score = box_score_fast(pred, points.reshape(-1, 2))
        if box_thresh > score:
            continue
        box = unclip(points, unclip_ratio).reshape(-1, 1, 2)
        box, sside = get_mini_boxes(box)
        if sside < min_size + 2:
            continue
        box = np.array(box)
        for i in range(box.shape[0]):
            box[i, 0] = max(0, min(round(box[i, 0] * width_scale), dest_width))
            box[i, 1] = max(0, min(round(box[i, 1] * height_scale), dest_height))
        boxes.append(box.astype(np.int16))
        scores.append(score)
    return boxes, scores


def sorted_boxes(dt_boxes):
    num_boxes = len(dt_boxes)
    order = sorted(range(num_boxes), key=lambda i: (dt_boxes[i][0][1], dt_boxes[i][0][0]))
    _boxes = [dt_boxes[i] for i in order]
    for i in range(num_boxes - 1):
        for j in range(i, -1, -1):
            if abs(int(_boxes[j + 1][0][1]) - int(_boxes[j][0][1])) < 10 and (_boxes[j + 1][0][0] < _boxes[j][0][0]):
                _boxes[j], _boxes[j + 1] = _boxes[j + 1], _boxes[j]
                order[j], order[j + 1] = order[j + 1], order[j]
            else:
                break
    return _boxes, order


# ---------------------------------------------------------------- crops

def get_rotate_crop_image(img, points):
    img_crop_width = int(max(np.linalg.norm(points[0] - points[1]), np.linalg.norm(points[2] - points[3])))
    img_crop_height = int(max(np.linalg.norm(points[0] - points[3]), np.linalg.norm(points[1] - points[2])))
    pts_std = np.float32([[0, 0], [img_crop_width, 0], [img_crop_width, img_crop_height], [0, img_crop_height]])
    M = cv2.getPerspectiveTransform(points, pts_std)
    dst_img = cv2.warpPerspective(img, M, (img_crop_width, img_crop_height), borderMode=cv2.BORDER_REPLICATE, flags=cv2.INTER_CUBIC)
    dst_img_height, dst_img_width = dst_img.shape[0:2]
    rotated = False
    if dst_img_height * 1.0 / dst_img_width >= 1.5:
        dst_img = np.rot90(dst_img)
        rotated = True
    return dst_img, rotated


def get_minarea_rect_crop(img, points):
    bounding_box = cv2.minAreaRect(np.array(points).astype(np.int32))
    points = sorted(list(snap(cv2.boxPoints(bounding_box)).astype(np.float32)), key=lambda x: x[0])
    if points[1][1] > points[0][1]:
        index_a, index_d = 0, 1
    else:
        index_a, index_d = 1, 0
    if points[3][1] > points[2][1]:
        index_b, index_c = 2, 3
    else:
        index_b, index_c = 3, 2
    box = np.array([points[index_a], points[index_b], points[index_c], points[index_d]])
    crop, rotated = get_rotate_crop_image(img, box)
    return crop, box, rotated


# ---------------------------------------------------------------- recognition

def rec_input(img, img_h=48, min_w=320, max_img_w=3200, step=160):
    """A line as the recognizer reads it alone: resized as the PaddleX rule resizes it, zero-padded to
    the next of the widths 320, 480 .. 3200."""
    h, w = img.shape[:2]
    ratio = w / float(h)
    img_w = int(img_h * max(min_w / img_h, ratio))
    if img_w > max_img_w:
        resized_image = cv2.resize(img, (max_img_w, img_h))
        resized_w = max_img_w
    else:
        resized_w = img_w if math.ceil(img_h * ratio) > img_w else int(math.ceil(img_h * ratio))
        resized_image = cv2.resize(img, (resized_w, img_h))
    width = min(max_img_w, (max(min_w, min(img_w, max_img_w)) + step - 1) // step * step)
    resized_image = resized_image.astype("float32")
    resized_image = resized_image.transpose((2, 0, 1)) / 255
    resized_image -= 0.5
    resized_image /= 0.5
    padding_im = np.zeros((3, img_h, width), dtype=np.float32)
    padding_im[:, :, 0:resized_w] = resized_image
    return padding_im


def ctc_decode(probs, characters):
    idx = probs.argmax(axis=-1)
    prob = probs.max(axis=-1)
    selection = np.ones(len(idx), dtype=bool)
    selection[1:] = idx[1:] != idx[:-1]
    selection &= idx != 0
    text = "".join(characters[i] for i in idx[selection])
    conf = prob[selection]
    score = float(np.mean(conf)) if len(conf) > 0 else 0.0
    return text, score


class Reader:
    def __init__(self, models_root, device="cpu", det="PP-OCRv6_small_det_onnx", rec="PP-OCRv6_medium_rec_onnx", cls="PP-LCNet_x1_0_textline_ori_onnx",
                 thresh=0.3, box_thresh=0.6, unclip_ratio=1.5, rec_batch=8, cls_rgb=True, flag_p180=0.5, retry_below=0.9, level_margin=0.1):
        self.det = session(os.path.join(models_root, det, "inference.onnx"), device)
        self.rec = session(os.path.join(models_root, rec, "inference.onnx"), device)
        self.cls = session(os.path.join(models_root, cls, "inference.onnx"), device)
        chars = read_dictionary(os.path.join(models_root, "PP-OCRv6_medium_rec_onnx", "inference.yml"))
        self.characters = ["blank"] + chars + [" "]
        self.thresh, self.box_thresh, self.unclip_ratio = thresh, box_thresh, unclip_ratio
        self.rec_batch = rec_batch
        self.cls_rgb = cls_rgb
        self.flag_p180 = flag_p180
        self.retry_below = retry_below
        self.level_margin = level_margin

    def detect(self, img):
        resized, shape = det_resize(img)
        tensor = normalize(resized, DET_MEAN, DET_STD).transpose((2, 0, 1))[None].astype(np.float32)
        pred = self.det.run(None, {"x": tensor})[0]
        boxes, scores = db_postprocess(pred[0, 0], shape, self.thresh, self.box_thresh, self.unclip_ratio)
        return boxes, scores, resized.shape[:2]

    def orient(self, crops):
        if not crops:
            return []
        inputs = []
        for crop in crops:
            image = cv2.resize(crop, (160, 80))
            if self.cls_rgb:
                image = image[:, :, ::-1]
            image = image.astype(np.float32)
            image = (image * np.float32(1.0 / 255.0) - np.array(DET_MEAN, np.float32)) / np.array(DET_STD, np.float32)
            inputs.append(image.transpose((2, 0, 1)))
        probs = self.cls.run(None, {"x": np.stack(inputs).astype(np.float32)})[0]
        return [(int(p.argmax()), float(p.max()), float(p[1])) for p in probs]

    def recognize(self, crops):
        """Each line as it reads alone; lines of one padded width share a run, eight at a time."""
        inputs = [rec_input(c) for c in crops]
        results = [None] * len(crops)
        widths = sorted(set(x.shape[2] for x in inputs))
        for width in widths:
            group = [i for i, x in enumerate(inputs) if x.shape[2] == width]
            for start in range(0, len(group), self.rec_batch):
                batch = group[start:start + self.rec_batch]
                tensor = np.stack([inputs[i] for i in batch]).astype(np.float32)
                probs = self.rec.run(None, {"x": tensor})[0]
                for k, i in enumerate(batch):
                    results[i] = ctc_decode(probs[k], self.characters)
        return results

    def read(self, img):
        boxes, det_scores, det_shape = self.detect(img)
        boxes, order = sorted_boxes(boxes)
        det_scores = [det_scores[i] for i in order]
        crops, turned90, directions, kept, kept_scores = [], [], [], [], []
        for box, det_score in zip(boxes, det_scores):
            crop, crop_box, rotated = get_minarea_rect_crop(img, box)
            if crop.shape[0] < 1 or crop.shape[1] < 1:
                continue
            kept.append(box)
            kept_scores.append(det_score)
            crops.append(np.ascontiguousarray(crop))
            turned90.append(rotated)
            a, b, d = crop_box[0], crop_box[1], crop_box[3]
            directions.append((float(d[0] - a[0]), float(d[1] - a[1])) if rotated else (float(b[0] - a[0]), float(b[1] - a[1])))
        orientations = self.orient(crops)
        upright = self.recognize(crops) if crops else []
        # A line the classifier takes for upside down, or whose reading scores below 0.9, is read
        # turned by half a turn too. The turned reading is kept when it scores higher; a line that runs
        # mostly across the picture only when the classifier says it is upside down, or when the
        # turned reading scores 0.1 higher.
        retry = [k for k in range(len(crops)) if orientations[k][2] >= self.flag_p180 or upright[k][1] < self.retry_below]
        turned_readings = self.recognize([cv2.rotate(crops[k], cv2.ROTATE_180) for k in retry]) if retry else []
        turned = {k: turned_readings[i] for i, k in enumerate(retry)}
        boxes, det_scores = kept, kept_scores
        lines = []
        for k, box in enumerate(boxes):
            text, score = upright[k]
            dx, dy = directions[k]
            steep = abs(dy) > abs(dx)
            margin = 0.0 if (steep or orientations[k][2] >= self.flag_p180) else self.level_margin
            flip = k in turned and turned[k][1] > score + margin
            if flip:
                text, score = turned[k]
            angle = math.degrees(math.atan2(dy, dx)) + (180 if flip else 0)
            angle = angle - 360 if angle > 180 else angle + 360 if angle <= -180 else angle
            lines.append({
                "box": [[int(p[0]), int(p[1])] for p in box],
                "det_score": round(float(det_scores[k]), 6),
                "turned90": bool(turned90[k]),
                "p180": round(orientations[k][2], 6),
                "upright": [upright[k][0], round(upright[k][1], 6)],
                "turned": [turned[k][0], round(turned[k][1], 6)] if k in turned else None,
                "flip": flip,
                "text": text,
                "score": round(score, 6),
                "angle": round(angle, 3),
                "length": round(math.hypot(dx, dy), 3),
            })
        return {"width": int(img.shape[1]), "height": int(img.shape[0]), "det_input": [int(det_shape[1]), int(det_shape[0])], "lines": lines}
