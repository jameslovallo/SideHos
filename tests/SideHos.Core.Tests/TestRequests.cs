using SideHos.Core.Models;
using SideHos.Core.Proxy;
using SideHos.Core.Validation;

namespace SideHos.Core.Tests;

internal static class TestRequests
{
    public const string LocalBaseUrl = "http://127.0.0.1:47831";

    public static NormalizedVideoRequest Minimal(string url) => Build(new VideoRequestDto { Url = url });

    public static NormalizedVideoRequest Build(VideoRequestDto dto)
    {
        var result = VideoRequestValidator.Validate(dto);
        if (!result.IsValid)
        {
            throw new InvalidOperationException($"Test request is invalid: {result.Error}");
        }

        return result.Video!;
    }

    public static StreamSession Session(VideoRequestDto dto, StreamSessionRegistry? registry = null)
    {
        registry ??= new StreamSessionRegistry();
        return registry.Create(Build(dto));
    }

    public static ProxyUrlBuilder Builder() => new(LocalBaseUrl);
}
