import { common } from '@kit.AbilityKit';
import { fileIo as fs, picker } from '@kit.CoreFileKit';
import { image } from '@kit.ImageKit';
import { photoAccessHelper } from '@kit.MediaLibraryKit';
import awauiBridge from 'libawaui_ohos_bridge.so';

const MAX_BYTES = 64 * 1024 * 1024;

async function choose(context: common.UIAbilityContext, photos: boolean): Promise<string> {
  if (photos) {
    const options = new photoAccessHelper.PhotoSelectOptions();
    options.MIMEType = photoAccessHelper.PhotoViewMIMETypes.IMAGE_TYPE;
    options.maxSelectNumber = 1;
    const result = await new photoAccessHelper.PhotoViewPicker().select(options);
    return result.photoUris[0] ?? '';
  }
  const options = new picker.DocumentSelectOptions();
  options.maxSelectNumber = 1;
  const result = await new picker.DocumentViewPicker(context).select(options);
  return result[0] ?? '';
}

async function jpeg(data: ArrayBuffer): Promise<ArrayBuffer> {
  const source = image.createImageSource(data);
  try {
    const size = (await source.getImageInfo()).size;
    const scale = Math.min(1, 2048 / Math.max(size.width, size.height));
    const pixels = await source.createPixelMap({
      desiredSize: {
        width: Math.max(1, Math.round(size.width * scale)),
        height: Math.max(1, Math.round(size.height * scale))
      }
    });
    try {
      const packer = image.createImagePacker();
      try {
        return await packer.packToData(pixels, { format: 'image/jpeg', quality: 85 });
      } finally {
        await packer.release();
      }
    } finally {
      await pixels.release();
    }
  } finally {
    await source.release();
  }
}

function isHeif(name: string, data: ArrayBuffer): boolean {
  if (/\.hei[cf]$/i.test(name)) return true;
  if (data.byteLength < 12) return false;
  const bytes = new Uint8Array(data, 4, 8);
  let brand = '';
  for (let i = 0; i < bytes.length; ++i) brand += String.fromCharCode(bytes[i]);
  return brand === 'ftypheic' || brand === 'ftypheix' || brand === 'ftypmif1';
}

// Only ArkTS can use the picker's temporary URI grant. Never forward the URI or retain it in a file.
export async function pickAttachment(context: common.UIAbilityContext, id: number, photos: boolean): Promise<void> {
  try {
    const uri = await choose(context, photos);
    if (!uri) {
      awauiBridge.fileResult(id, 0);
      return;
    }
    const file = await fs.open(uri, fs.OpenMode.READ_ONLY);
    let name = '';
    let data: ArrayBuffer;
    try {
      name = file.name;
      const size = (await fs.stat(file.fd)).size;
      if (size > MAX_BYTES) {
        awauiBridge.fileResult(id, -2);
        return;
      }
      data = new ArrayBuffer(size);
      const target = new Uint8Array(data);
      const chunk = new ArrayBuffer(Math.min(1024 * 1024, size));
      let position = 0;
      while (position < size) {
        const count = await fs.read(file.fd, chunk, { length: Math.min(chunk.byteLength, size - position) });
        if (count <= 0) throw new Error('Incomplete file');
        target.set(new Uint8Array(chunk, 0, count), position);
        position += count;
      }
    } finally {
      await fs.close(file);
    }
    if (isHeif(name, data)) {
      data = await jpeg(data);
      const dot = name.lastIndexOf('.');
      name = (dot > 0 ? name.substring(0, dot) : name) + '.jpg';
    }
    awauiBridge.fileResult(id, 1, name, data);
  } catch {
    awauiBridge.fileResult(id, -1);
  }
}
