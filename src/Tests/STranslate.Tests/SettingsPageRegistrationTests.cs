using Microsoft.Extensions.DependencyInjection;
using STranslate.Core;
using STranslate.Views.Pages;

namespace STranslate.Tests;

public class SettingsPageRegistrationTests
{
    [Fact]
    public void AddSettingsPagesPreservesScopedRegistrationsFromNamespaceScan()
    {
        var services = new ServiceCollection();
        services.AddSettingsPages();

        // 仅在测试中按旧规则扫描，让新增页面或 ViewModel 漏注册时能直接定位到类型。
        var expected = typeof(GeneralPage).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && !type.IsNested
                && type.Namespace is { } ns
                && (ns.StartsWith("STranslate.Views.Pages", StringComparison.InvariantCultureIgnoreCase)
                    || ns.StartsWith("STranslate.ViewModels.Pages", StringComparison.InvariantCultureIgnoreCase)));

        Assert.Equal(expected.OrderBy(type => type.FullName),
            services.Select(service => service.ServiceType).OrderBy(type => type.FullName));
        Assert.All(services, service =>
        {
            Assert.Equal(ServiceLifetime.Scoped, service.Lifetime);
            Assert.Equal(service.ServiceType, service.ImplementationType);
        });
    }

    [Fact]
    public void AddSettingsPagesKeepsExistingRegistrationsWithoutDuplicates()
    {
        var services = new ServiceCollection();
        services.AddSingleton<GeneralPage>();
        var original = Assert.Single(services);

        services.AddSettingsPages();
        Assert.Same(original, Assert.Single(services, service => service.ServiceType == typeof(GeneralPage)));

        var first = services.ToArray();
        services.AddSettingsPages();
        Assert.Equal(first, services);
    }
}
