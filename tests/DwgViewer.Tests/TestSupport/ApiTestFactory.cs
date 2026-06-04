using DwgViewer.Dtos;
using DwgViewer.Mapping;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace DwgViewer.Tests.TestSupport;

/// <summary>
/// <see cref="WebApplicationFactory{TEntryPoint}"/> tailored to DwgViewer:
/// replaces the real ACadSharp-backed mapper with an NSubstitute that returns
/// a trivial DTO by default, so endpoint integration tests don't pay the cost
/// of real DWG parsing and don't crash on the fake-header DWG bodies the
/// upload tests use.
/// </summary>
internal sealed class ApiTestFactory : WebApplicationFactory<Program>
{
    private Action<IServiceCollection>? _additionalConfigure;

    /// <summary>
    /// The default mapper substitute. Tests may rewire its <c>Map(...)</c>
    /// behaviour or replace it entirely via <see cref="WithServices"/>.
    /// </summary>
    public IDwgMapper DefaultMapper { get; } = CreateDefaultMapper();

    /// <summary>
    /// Adds per-test DI overrides on top of the defaults. Returns <c>this</c>
    /// for fluent chaining. Apply BEFORE the first <c>CreateClient()</c> call.
    /// </summary>
    public ApiTestFactory WithServices(Action<IServiceCollection> configure)
    {
        _additionalConfigure = configure;
        return this;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDwgMapper>();
            services.AddScoped<IDwgMapper>(_ => DefaultMapper);
            _additionalConfigure?.Invoke(services);
        });
    }

    public static DwgDocumentDto TrivialDto() => new(
        new HeaderDto("AC1032", "mm",
            new BoundingBoxDto(new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 })),
        Array.Empty<LayerDto>(),
        new Dictionary<string, BlockDto>(),
        Array.Empty<EntityDto>(),
        new Dictionary<string, int>());

    private static IDwgMapper CreateDefaultMapper()
    {
        var mapper = Substitute.For<IDwgMapper>();
        mapper.Map(Arg.Any<string>(), Arg.Any<IProgress<MapperProgress>>())
            .Returns(_ => TrivialDto());
        return mapper;
    }
}
