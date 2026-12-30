// Pure AwAUI.HarmonyOS ArkUI XComponent / NAPI host bridge for Octopus Mobile (zero Avalonia.OpenHarmony).
#include <ace/xcomponent/native_interface_xcomponent.h>
#include <hilog/log.h>
#include <napi/native_api.h>
#include <native_vsync/native_vsync.h>
#include <chrono>
#include <mutex>
#include <memory>
#include <cstdint>
#include <cstring>
#include <string>

#undef LOG_TAG
#define LOG_TAG "OctopusAwAUI"
#undef LOG_DOMAIN
#define LOG_DOMAIN 0x0204

extern "C" {
int octopus_ohos_init(int pixelWidth, int pixelHeight, double density, void (*request)(int), void (*keyboard)(int, int),
                      int (*service)(int, int, const uint8_t*, int));
void octopus_ohos_file_result(int id, int status, const char* name, int nameLength, const void* bytes, int length);
int octopus_ohos_cursor_text(int before, char16_t* buffer, int capacity);
uint8_t awaui_ohos_ime_commit(const char* text, int length, int cursor);
uint8_t awaui_ohos_ime_delete_backward(void);
uint8_t awaui_ohos_ime_delete_forward(void);
uint8_t awaui_ohos_ime_editor_action(int action);
void octopus_ohos_shutdown(void);
int octopus_ohos_open_uri(const uint8_t* utf8Uri, int byteLength);
void octopus_ohos_notify_network_changed(void);

void awaui_ohos_surface_created(void* nativeWindow, int width, int height, double density);
void awaui_ohos_surface_changed(int width, int height, double density);
void awaui_ohos_surface_destroyed(void);
void awaui_ohos_lifecycle(int state);
uint8_t awaui_ohos_back_pressed(void);
void awaui_ohos_safe_area(double left, double top, double right, double bottom, double keyboardHeight);
void awaui_ohos_touch(int type, int tool, int64_t id, float x, float y, float pressure, int64_t timestamp, uint8_t predicted);
void awaui_ohos_vsync(int64_t timestamp);
int awaui_ohos_drain_dispatcher(void);
}

static double g_density = 3.0;
static std::mutex g_scheduleLock;
static napi_threadsafe_function g_ui = nullptr;
static OH_NativeVSync* g_vsync = nullptr;

// Deliver frames directly on the ArkUI thread. Posting a frame to the managed dispatcher would
// allow the frame's own dispatcher drain to recursively deliver another frame on slow devices.
struct UiEvent {
    enum Kind { Wake, Frame, Keyboard, Service } kind;
    int64_t timestamp = 0;
    int type = 0;
    int enter = 0;
    std::string text{};
};

static void Deliver(napi_env env, napi_value dispatch, void*, void* data) {
    std::unique_ptr<UiEvent> event(static_cast<UiEvent*>(data));
    if (env == nullptr || !event) return;
    if (event->kind == UiEvent::Wake) {
        awaui_ohos_drain_dispatcher();
    } else if (event->kind == UiEvent::Frame) {
        awaui_ohos_vsync(event->timestamp);
    } else {
        napi_value receiver, args[4];
        napi_get_undefined(env, &receiver);
        napi_create_int32(env, event->kind == UiEvent::Keyboard ? -1 : event->type, &args[0]);
        napi_create_int32(env, event->type, &args[1]);
        napi_create_int32(env, event->enter, &args[2]);
        napi_create_string_utf8(env, event->text.data(), event->text.size(), &args[3]);
        if (napi_call_function(env, receiver, dispatch, 4, args, nullptr) != napi_ok &&
            event->kind == UiEvent::Service && event->type != 2) {
            octopus_ohos_file_result(event->enter, -1, nullptr, 0, nullptr, 0);
        }
    }
}

static bool PostLocked(UiEvent event) {
    if (!g_ui) return false;
    auto data = std::make_unique<UiEvent>(std::move(event));
    if (napi_call_threadsafe_function(g_ui, data.get(), napi_tsfn_nonblocking) != napi_ok) return false;
    data.release();
    return true;
}

static int Service(int id, int type, const uint8_t* text, int length) {
    std::lock_guard<std::mutex> lock(g_scheduleLock);
    UiEvent event{UiEvent::Service, 0, type, id};
    if (text && length > 0) event.text.assign(reinterpret_cast<const char*>(text), length);
    return PostLocked(std::move(event));
}

static void Keyboard(int type, int enter) {
    std::lock_guard<std::mutex> lock(g_scheduleLock);
    PostLocked({UiEvent::Keyboard, 0, type, enter});
}

static void OnVSync(long long timestamp, void*) {
    std::lock_guard<std::mutex> lock(g_scheduleLock);
    PostLocked({UiEvent::Frame, timestamp});
}

static void Request(int frame) {
    std::lock_guard<std::mutex> lock(g_scheduleLock);
    if (!g_ui) return;
    if (frame && g_vsync && OH_NativeVSync_RequestFrame(g_vsync, OnVSync, nullptr) == 0) return;
    const auto now = std::chrono::steady_clock::now().time_since_epoch();
    auto timestamp = std::chrono::duration_cast<std::chrono::nanoseconds>(now).count();
    PostLocked({frame ? UiEvent::Frame : UiEvent::Wake, timestamp});
}

static bool StartScheduler(napi_env env, napi_value dispatch) {
    std::lock_guard<std::mutex> lock(g_scheduleLock);
    if (g_ui) return true;
    napi_value name = nullptr;
    napi_create_string_utf8(env, "OctopusUI", NAPI_AUTO_LENGTH, &name);
    if (napi_create_threadsafe_function(env, dispatch, nullptr, name, 0, 1, nullptr, nullptr,
                                        nullptr, Deliver, &g_ui) != napi_ok) return false;
    g_vsync = OH_NativeVSync_Create("OctopusUI", 9);
    return true;
}

static void StopScheduler() {
    OH_NativeVSync* vsync;
    {
        std::lock_guard<std::mutex> lock(g_scheduleLock);
        if (g_ui) napi_release_threadsafe_function(g_ui, napi_tsfn_abort);
        g_ui = nullptr;
        vsync = g_vsync;
        g_vsync = nullptr;
    }
    if (vsync) OH_NativeVSync_Destroy(vsync);
}

static void OnSurfaceCreatedCB(OH_NativeXComponent* component, void* window) {
    uint64_t width = 1080;
    uint64_t height = 2340;
    if (component != nullptr) {
        OH_NativeXComponent_GetXComponentSize(component, window, &width, &height);
    }
    octopus_ohos_init(static_cast<int>(width), static_cast<int>(height), g_density, Request, Keyboard, Service);
    awaui_ohos_surface_created(window, static_cast<int>(width), static_cast<int>(height), g_density);
    OH_LOG_INFO(LOG_APP, "AwAUI surface created (%{public}llu x %{public}llu)",
                static_cast<unsigned long long>(width), static_cast<unsigned long long>(height));
}

static void OnSurfaceChangedCB(OH_NativeXComponent* component, void* window) {
    uint64_t width = 1080;
    uint64_t height = 2340;
    if (component != nullptr) {
        OH_NativeXComponent_GetXComponentSize(component, window, &width, &height);
    }
    awaui_ohos_surface_changed(static_cast<int>(width), static_cast<int>(height), g_density);
}

static void OnSurfaceDestroyedCB(OH_NativeXComponent* /*component*/, void* /*window*/) {
    awaui_ohos_surface_destroyed();
}

static void DispatchTouchEventCB(OH_NativeXComponent* component, void* window) {
    OH_NativeXComponent_TouchEvent event{};
    if (OH_NativeXComponent_GetTouchEvent(component, window, &event) != OH_NATIVEXCOMPONENT_RESULT_SUCCESS) return;
    for (uint32_t i = 0; i < event.numPoints; ++i) {
        const auto& point = event.touchPoints[i];
        auto tool = OH_NATIVEXCOMPONENT_TOOL_TYPE_FINGER;
        OH_NativeXComponent_GetTouchPointToolType(component, i, &tool);
        awaui_ohos_touch(point.type, tool, point.id, point.x, point.y, point.force, point.timeStamp, 0);
    }
}

static OH_NativeXComponent_Callback g_xcomponentCallback = {
    OnSurfaceCreatedCB,
    OnSurfaceChangedCB,
    OnSurfaceDestroyedCB,
    DispatchTouchEventCB,
};

static napi_value NapiInit(napi_env env, napi_callback_info info) {
    size_t argc = 4;
    napi_value args[4]{};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t width = 1080;
    int32_t height = 2340;
    double density = 3.0;
    if (argc >= 1) napi_get_value_int32(env, args[0], &width);
    if (argc >= 2) napi_get_value_int32(env, args[1], &height);
    if (argc >= 3) napi_get_value_double(env, args[2], &density);
    g_density = density > 0.0 ? density : 3.0;
    int ok = argc == 4 && StartScheduler(env, args[3]) && octopus_ohos_init(width, height, g_density, Request, Keyboard, Service);
    if (!ok) StopScheduler();
    napi_value result = nullptr;
    napi_get_boolean(env, ok != 0, &result);
    return result;
}

static napi_value NapiFileResult(napi_env env, napi_callback_info info) {
    size_t count = 4;
    napi_value args[4]{};
    int32_t id = 0, status = -1;
    napi_get_cb_info(env, info, &count, args, nullptr, nullptr);
    if (count == 0 || napi_get_value_int32(env, args[0], &id) != napi_ok) return nullptr;
    size_t length = 0, nameLength = 0;
    void* bytes = nullptr;
    char name[4097]{};
    if (count >= 2) napi_get_value_int32(env, args[1], &status);
    if (status == 1) {
        if (count != 4 || napi_get_value_string_utf8(env, args[2], name, sizeof(name), &nameLength) != napi_ok ||
            napi_get_arraybuffer_info(env, args[3], &bytes, &length) != napi_ok) status = -1;
        if (length > 64 * 1024 * 1024) status = -2;
    }
    octopus_ohos_file_result(id, status, name, static_cast<int>(nameLength), bytes, status == 1 ? static_cast<int>(length) : 0);
    return nullptr;
}

static napi_value NapiCommit(napi_env env, napi_callback_info info) {
    size_t count = 1, length = 0;
    napi_value arg = nullptr;
    napi_get_cb_info(env, info, &count, &arg, nullptr, nullptr);
    if (!count || napi_get_value_string_utf8(env, arg, nullptr, 0, &length) != napi_ok || length > INT32_MAX) return nullptr;
    std::string text(length, '\0');
    if (napi_get_value_string_utf8(env, arg, text.data(), length + 1, &length) == napi_ok) {
        awaui_ohos_ime_commit(text.data(), static_cast<int>(length), 1);
    }
    return nullptr;
}

static napi_value NapiEdit(napi_env env, napi_callback_info info) {
    napi_value args[2]{};
    size_t count = 2;
    int32_t op = 0, value = 0;
    napi_get_cb_info(env, info, &count, args, nullptr, nullptr);
    if (count != 2 || napi_get_value_int32(env, args[0], &op) != napi_ok ||
        napi_get_value_int32(env, args[1], &value) != napi_ok) return nullptr;
    if (op == 0) awaui_ohos_ime_editor_action(value);
    else for (int i = 0; i < value && i < 4096; ++i) {
        if (!(op < 0 ? awaui_ohos_ime_delete_backward() : awaui_ohos_ime_delete_forward())) break;
    }
    return nullptr;
}

static napi_value NapiCursor(napi_env env, napi_callback_info info) {
    napi_value args[2]{}, result = nullptr;
    size_t count = 2;
    int32_t length = 0;
    bool before = false;
    napi_get_cb_info(env, info, &count, args, nullptr, nullptr);
    if (count != 2 || napi_get_value_bool(env, args[0], &before) != napi_ok ||
        napi_get_value_int32(env, args[1], &length) != napi_ok) return nullptr;
    char16_t buffer[4096];
    int used = octopus_ohos_cursor_text(before, buffer, length > 4096 ? 4096 : length);
    napi_create_string_utf16(env, buffer, used, &result);
    return result;
}

static napi_value NapiSafeArea(napi_env env, napi_callback_info info) {
    size_t count = 5;
    napi_value args[5]{};
    double px[5]{};
    napi_get_cb_info(env, info, &count, args, nullptr, nullptr);
    if (count != 5) return nullptr;
    for (size_t i = 0; i < count; ++i) {
        if (napi_get_value_double(env, args[i], &px[i]) != napi_ok) return nullptr;
    }
    awaui_ohos_safe_area(px[0], px[1], px[2], px[3], px[4]);
    return nullptr;
}

static napi_value NapiSetLifecycle(napi_env env, napi_callback_info info) {
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    int32_t state = 0;
    if (argc >= 1) napi_get_value_int32(env, args[0], &state);
    awaui_ohos_lifecycle(state);
    return nullptr;
}

static napi_value NapiBackPressed(napi_env env, napi_callback_info /*info*/) {
    int handled = awaui_ohos_back_pressed();
    napi_value result = nullptr;
    napi_get_boolean(env, handled != 0, &result);
    return result;
}

static napi_value NapiOpenUri(napi_env env, napi_callback_info info) {
    size_t argc = 1;
    napi_value args[1] = {nullptr};
    napi_get_cb_info(env, info, &argc, args, nullptr, nullptr);
    size_t len = 0;
    if (argc < 1 || napi_get_value_string_utf8(env, args[0], nullptr, 0, &len) != napi_ok || len == 0) {
        return nullptr;
    }
    std::string uri(len, '\0');
    napi_get_value_string_utf8(env, args[0], uri.data(), len + 1, &len);
    octopus_ohos_open_uri(reinterpret_cast<const uint8_t*>(uri.data()), static_cast<int>(len));
    return nullptr;
}

static napi_value NapiNotifyNetworkChanged(napi_env /*env*/, napi_callback_info /*info*/) {
    octopus_ohos_notify_network_changed();
    return nullptr;
}

static napi_value NapiShutdown(napi_env /*env*/, napi_callback_info /*info*/) {
    octopus_ohos_shutdown();
    StopScheduler();
    return nullptr;
}

static napi_value InitModule(napi_env env, napi_value exports) {
    napi_property_descriptor desc[] = {
        {"init", nullptr, NapiInit, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"fileResult", nullptr, NapiFileResult, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"commit", nullptr, NapiCommit, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"edit", nullptr, NapiEdit, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"cursor", nullptr, NapiCursor, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"safeArea", nullptr, NapiSafeArea, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"setLifecycle", nullptr, NapiSetLifecycle, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"backPressed", nullptr, NapiBackPressed, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"openUri", nullptr, NapiOpenUri, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"notifyNetworkChanged", nullptr, NapiNotifyNetworkChanged, nullptr, nullptr, nullptr, napi_default, nullptr},
        {"shutdown", nullptr, NapiShutdown, nullptr, nullptr, nullptr, napi_default, nullptr},
    };
    napi_define_properties(env, exports, sizeof(desc) / sizeof(desc[0]), desc);

    napi_value exportInstance = nullptr;
    if (napi_get_named_property(env, exports, OH_NATIVE_XCOMPONENT_OBJ, &exportInstance) == napi_ok) {
        OH_NativeXComponent* xcomponent = nullptr;
        if (napi_unwrap(env, exportInstance, reinterpret_cast<void**>(&xcomponent)) == napi_ok && xcomponent != nullptr) {
            OH_NativeXComponent_RegisterCallback(xcomponent, &g_xcomponentCallback);
        }
    }
    return exports;
}

static napi_module g_module = {
    1,
    0,
    nullptr,
    InitModule,
    "awaui_ohos_bridge",
    nullptr,
    {0},
};

extern "C" __attribute__((constructor)) void RegisterAwAUIModule(void) {
    napi_module_register(&g_module);
}
