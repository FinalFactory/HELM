using Helm.App.ViewModels.Pages;
using Helm.Core.Sensors;
using Helm.Runtime.Settings;

namespace Helm.App.Tests.Pages;

public sealed class StoragePageViewModelTests
{
    private static (PageFakeSession Session, StoragePageViewModel Page) Create(PageFakeOptions? options = null)
    {
        var session = new PageFakeSession(options);
        var page = new StoragePageViewModel(session, TestData.Inline);
        page.SetActive(true);
        return (session, page);
    }

    [Fact]
    public void Lists_every_disk_with_model_capacity_rates_and_active_time()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.Equal(["nvme0n1", "sda"], page.Disks.Select(d => d.Name));
            Assert.Equal("2", page.DiskCountText);
            var nvme = page.Disks[0];
            Assert.Equal("Samsung SSD 990 PRO 2TB", nvme.ModelText);
            Assert.Equal("1.8 TiB", nvme.CapacityText);
            Assert.EndsWith("MiB/s", nvme.ReadText, StringComparison.Ordinal);
            Assert.EndsWith(" %", nvme.ActiveText, StringComparison.Ordinal);
            Assert.InRange(nvme.ActiveFraction, 0.1, 0.33);
            Assert.StartsWith("Read operations ", nvme.ExtraText, StringComparison.Ordinal);
            Assert.StartsWith("Samsung SSD 990 PRO 2TB · Read operations ", nvme.DetailText, StringComparison.Ordinal);
            Assert.Equal("WDC WD80EFZZ-68BTXN0", page.Disks[1].DetailText);
            Assert.Equal(SensorId.Create(PageDeviceProvider.Nvme, "read"), nvme.ReadSensor);
            Assert.Equal(SensorId.Create(PageDeviceProvider.Nvme, "write"), nvme.WriteSensor);
            Assert.Equal(new SensorId("storage/read"), page.ReadSensor);
            Assert.Equal(new SensorId("storage/write"), page.WriteSensor);
        }
    }

    [Fact]
    public void Temperature_comes_from_the_disk_temperature_role_and_is_a_dash_otherwise()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.True(page.HasTemperatures);
            Assert.Equal("47.0 °C", page.Disks[0].TemperatureText);
            Assert.False(page.Disks[0].IsHot);
            Assert.Equal(SensorFormatter.NotAvailable, page.Disks[1].TemperatureText);
        }

        var (coolSession, cool) = Create(new PageFakeOptions { DiskTemperature = false });
        using (coolSession)
        using (cool)
        {
            Assert.False(cool.HasTemperatures);
        }
    }

    [Fact]
    public void Temperature_follows_the_unit_setting()
    {
        var settings = new HelmSettings();
        settings.Display.TemperatureUnit = TemperatureUnit.Fahrenheit;
        var (session, page) = Create(new PageFakeOptions { Settings = settings });
        using (session)
        using (page)
        {
            Assert.EndsWith("°F", page.Disks[0].TemperatureText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Linux_psi_io_pressure_shows_as_tiles()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            Assert.True(page.HasExtras);
            Assert.Equal("I/O PRESSURE", page.ExtrasTitle);
            Assert.Equal(["PRESSURE (SOME)", "PRESSURE (FULL)"], page.Extras.Select(t => t.Label));
            Assert.Equal("%", page.Extras[0].Unit);
            Assert.Equal(100, page.Extras[0].SparkMaximum);
            Assert.Equal(new SensorId("storage/pressure/some"), page.Extras[0].Sensor);
        }

        var (plainSession, plain) = Create(new PageFakeOptions { Pressure = false });
        using (plainSession)
        using (plain)
        {
            Assert.False(plain.HasExtras);
            Assert.Empty(plain.Extras);
        }
    }

    [Fact]
    public void A_platform_without_disks_explains_instead_of_an_empty_list()
    {
        var (session, page) = Create(new PageFakeOptions { Disks = false, Pressure = false });
        using (session)
        using (page)
        {
            Assert.Empty(page.Disks);
            Assert.Equal("This platform reports totals only, no individual disks.", page.EmptyText);
        }
    }

    [Fact]
    public void Values_refresh_with_every_sample_while_visible()
    {
        var (session, page) = Create();
        using (session)
        using (page)
        {
            var before = page.Disks[0].Now;
            session.Tick();
            Assert.True(page.Disks[0].Now > before);
            Assert.Equal(session.Latest.Time, page.Extras[0].Now);
        }
    }
}
