using AwAUI.Platform;
using Octopus.Mobile.Terminals;

namespace Octopus.Mobile.Ohos;

// Picker URI grants belong to ArkTS. Copy the bounded result before returning to the native caller.
internal sealed class OhosFilePicker
{
    private static int s_nextId;
    private readonly Lock _gate = new();
    private int _requestId;
    private TaskCompletionSource<IReadOnlyList<StorageFile>>? _pending;

    public Task<IReadOnlyList<StorageFile>> OpenAsync(FilePickerOptions options, Func<int, bool, bool> post)
    {
        var images = options.FileTypes.Any(type => type.MimeTypes.Contains("image/*"));
        var request = new TaskCompletionSource<IReadOnlyList<StorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Interlocked.Increment(ref s_nextId);
        lock (_gate)
        {
            if (_pending is not null) return Task.FromResult<IReadOnlyList<StorageFile>>([]);
            _pending = request;
            _requestId = id;
        }

        if (!post(id, images)) Complete(id, -1, "", []);
        return request.Task;
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _pending?.TrySetResult([]);
            _pending = null;
        }
    }

    public void Complete(int id, int status, string name, ReadOnlySpan<byte> data)
    {
        TaskCompletionSource<IReadOnlyList<StorageFile>> request;
        lock (_gate)
        {
            if (_pending is null || _requestId != id) return;
            request = _pending;
            _pending = null;
        }

        if (status == 0)
        {
            request.TrySetResult([]);
        }
        else if (status == -2 || data.Length > ImagePicking.MaxReadBytes)
        {
            request.TrySetException(new ImageTooLargeException());
        }
        else if (status != 1 || string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            request.TrySetException(new InvalidDataException());
        }
        else
        {
            request.TrySetResult([new PickedFile(name, data.ToArray())]);
        }
    }

    private sealed class PickedFile(string name, byte[] bytes) : StorageFile
    {
        public override string Name => name;
        public override string Path => "";
        public override Task<long> GetSizeAsync() => Task.FromResult(bytes.LongLength);
        public override Task<Stream> OpenReadAsync() => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
        public override Task<Stream> OpenWriteAsync() => throw new NotSupportedException();
    }
}
