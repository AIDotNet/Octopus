import { AbilityConstant, Configuration, UIAbility, Want } from '@kit.AbilityKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { KeyboardAvoidMode, display, window } from '@kit.ArkUI';
import { hilog } from '@kit.PerformanceAnalysisKit';
import inputMethod from '@ohos.inputMethod';
import { pickAttachment } from './AttachmentPicker';
import awauiBridge from 'libawaui_ohos_bridge.so';

const LOG_DOMAIN = 0x0204;
const LOG_TAG = 'OctopusAwAUI';
// AwAUI.Platform.AppLifecycle reserves 2 for Inactive. Foreground restores presentation before activation.
const LIFECYCLE_ACTIVE = 1;
const LIFECYCLE_BACKGROUND = 3;
const LIFECYCLE_FOREGROUND = 4;

export default class EntryAbility extends UIAbility {
  private pendingUri: string | undefined = undefined;
  private initialized: boolean = false;
  private foreground: boolean = false;
  private ime: inputMethod.InputMethodController = inputMethod.getController();
  private keyboardType: number = -1;
  private enterType: number = 0;
  private attached: boolean = false;
  private keyboardRevision: number = 0;
  private imeQueue: Promise<void> = Promise.resolve();

  private updateKeyboard(): void {
    // Keep every detach, even if the ability resumes before the queue drains. Only the newest attach is relevant.
    const detach = !this.initialized || !this.foreground || this.keyboardType < 0;
    const revision = ++this.keyboardRevision;
    this.imeQueue = this.imeQueue.then(async () => {
      if (detach) {
        if (this.attached) {
          this.attached = false;
          this.ime.off('insertText');
          this.ime.off('deleteLeft');
          this.ime.off('deleteRight');
          this.ime.off('sendFunctionKey');
          this.ime.off('getLeftTextOfCursor');
          this.ime.off('getRightTextOfCursor');
          await this.ime.detach();
        }
        return;
      }
      if (revision !== this.keyboardRevision) return;
      const config: inputMethod.TextConfig = {
        inputAttribute: {
          textInputType: this.keyboardType as inputMethod.TextInputType,
          enterKeyType: this.enterType as inputMethod.EnterKeyType
        }
      };
      await this.ime.attach(true, config);
      if (this.attached) return;
      this.attached = true;
      this.ime.on('insertText', (text: string) => awauiBridge.commit(text));
      this.ime.on('deleteLeft', (count: number) => awauiBridge.edit(-1, count));
      this.ime.on('deleteRight', (count: number) => awauiBridge.edit(1, count));
      this.ime.on('sendFunctionKey', (key: inputMethod.FunctionKey) => awauiBridge.edit(0, key.enterKeyType));
      this.ime.on('getLeftTextOfCursor', (length: number) => awauiBridge.cursor(true, length));
      this.ime.on('getRightTextOfCursor', (length: number) => awauiBridge.cursor(false, length));
    }).catch((error: Error) => {
      hilog.error(LOG_DOMAIN, LOG_TAG, 'Unable to update keyboard: %{public}s', error.name);
    });
  }

  onCreate(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
  }

  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
    if (this.initialized) {
      this.flushPendingUri();
    }
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    try {
      const mainWindow = windowStage.getMainWindowSync();
      const props = mainWindow.getWindowProperties();
      const rect = props.windowRect;
      const density = display.getDefaultDisplaySync().densityPixels;
      this.initialized = awauiBridge.init(rect.width > 0 ? rect.width : 1080, rect.height > 0 ? rect.height : 2340, density,
        (kind: number, type: number, value: number, text: string) => {
          if (kind === -1) {
            this.keyboardType = type;
            this.enterType = value;
            this.updateKeyboard();
          } else if (kind === 2) {
            this.context.openLink(text).catch((error: Error) => {
              hilog.error(LOG_DOMAIN, LOG_TAG, 'Unable to open link: %{public}s', error.name);
            });
          } else {
            pickAttachment(this.context, value, kind === 1);
          }
        });
      if (!this.initialized) {
        hilog.error(LOG_DOMAIN, LOG_TAG, 'Native UI initialization failed');
        return;
      }

      windowStage.loadContent('pages/Index', (error: BusinessError) => {
        if (error && error.code) {
          hilog.error(LOG_DOMAIN, LOG_TAG, 'loadContent failed: %{public}d', error.code);
          return;
        }
        if (this.initialized) this.observeInsets(mainWindow);
      });
      this.flushPendingUri();
    } catch (error) {
      hilog.error(LOG_DOMAIN, LOG_TAG, 'onWindowStageCreate error: %{public}s', (error as Error).message);
    }
  }

  private observeInsets(mainWindow: window.Window): void {
    try {
      const ui = mainWindow.getUIContext();
      ui.setKeyboardAvoidMode(KeyboardAvoidMode.NONE);
      let keyboardHeight = 0;
      const applyInsets = (): void => {
        if (!this.initialized) return;
        const system = mainWindow.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
        const nav = mainWindow.getWindowAvoidArea(window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR);
        awauiBridge.safeArea(Math.max(system.leftRect.width, nav.leftRect.width),
          Math.max(system.topRect.height, nav.topRect.height), Math.max(system.rightRect.width, nav.rightRect.width),
          Math.max(system.bottomRect.height, nav.bottomRect.height), keyboardHeight);
      };
      mainWindow.on('avoidAreaChange', applyInsets);
      mainWindow.on('keyboardHeightChange', (height: number) => {
        if (!this.initialized) return;
        // AwAUI needs only the part of the keyboard overlapping its surface.
        const root = ui.getComponentUtils().getRectangleById('octopusRoot');
        const gap = Math.max(0, mainWindow.getWindowProperties().windowRect.height - root.windowOffset.y - root.size.height);
        keyboardHeight = Math.max(0, height - gap);
        applyInsets();
      });
      applyInsets();
    } catch (error) {
      hilog.error(LOG_DOMAIN, LOG_TAG, 'observeInsets error: %{public}s', (error as Error).message);
    }
  }

  onWindowStageWillDestroy(_windowStage: window.WindowStage): void {
    this.initialized = false;
    this.keyboardType = -1;
    this.updateKeyboard();
    awauiBridge.shutdown();
  }

  onForeground(): void {
    this.foreground = true;
    this.updateKeyboard();
    if (this.initialized) {
      awauiBridge.setLifecycle(LIFECYCLE_FOREGROUND);
      awauiBridge.setLifecycle(LIFECYCLE_ACTIVE);
    }
  }

  onBackground(): void {
    this.foreground = false;
    this.updateKeyboard();
    if (this.initialized) {
      awauiBridge.setLifecycle(LIFECYCLE_BACKGROUND);
    }
  }

  onConfigurationUpdate(_config: Configuration): void {
    // Theme and orientation updates are driven by AwAUI.HarmonyOS native callbacks.
  }

  private captureIncomingUri(want: Want): void {
    if (want.uri !== undefined && want.uri.length > 0) {
      this.pendingUri = want.uri;
    }
  }

  private flushPendingUri(): void {
    if (this.pendingUri !== undefined && this.pendingUri.length > 0) {
      const uri = this.pendingUri;
      this.pendingUri = undefined;
      awauiBridge.openUri(uri);
    }
  }
}
