export function init(pixelWidth: number, pixelHeight: number, density: number, dispatch: (kind: number, type: number, value: number, text: string) => void): boolean;
export function fileResult(id: number, status: number, name?: string, data?: ArrayBuffer): void;
export function commit(text: string): void;
export function edit(direction: number, countOrAction: number): void;
export function cursor(before: boolean, length: number): string;
export function safeArea(left: number, top: number, right: number, bottom: number, keyboard: number): void;
export function setLifecycle(state: number): void;
export function backPressed(): boolean;
export function openUri(uri: string): void;
export function notifyNetworkChanged(): void;
export function shutdown(): void;

const awauiBridge: {
  init: typeof init;
  fileResult: typeof fileResult;
  commit: typeof commit;
  edit: typeof edit;
  cursor: typeof cursor;
  safeArea: typeof safeArea;
  setLifecycle: typeof setLifecycle;
  backPressed: typeof backPressed;
  openUri: typeof openUri;
  notifyNetworkChanged: typeof notifyNetworkChanged;
  shutdown: typeof shutdown;
};

export default awauiBridge;
