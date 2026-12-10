using System.Collections.Immutable;
using Xunit;

namespace Extrode.JauntyQ.Generator.Tests;

public class CommonDirectoryPrefixTests
{
    [Theory]
    [InlineData("db/", "db/GetAll.sql")]
    [InlineData("", "GetAll.sql")]
    [InlineData("db/", "GetAll.sql", "db/Products/GetAll.sql")]
    [InlineData("db/x/", "db/x/A/a.sql", "db/x/B/b.sql")]
    [InlineData("DB/", "DB/A/a.sql", "db/B/b.sql")]
    [InlineData("", "aa/x/E/F.sql", "ab/x/E/G.sql")]
    [InlineData("db/", "db/A/x.sql", "db/sub/B/y.sql")]
    [InlineData("db/", "db/sub/B/y.sql", "db/A/x.sql")]
    [InlineData("db/", "db/sub/B/y.sql", "db/subway/A/x.sql")]
    public void ComputeCommonDirectoryPrefix(string expected, params string[] paths)
        => Assert.Equal(expected, JauntyQGenerator.ComputeCommonDirectoryPrefix(ImmutableArray.Create(paths)));

    [Theory]
    [InlineData("/p/shop/", "/p/shop/Products/GetAll.sql", "/p/shop/Products/GetById.sql")]
    [InlineData("/p/shop/", "/p/shop/Products/GetAll.sql", "/p/shop/Orders/Get.sql")]
    [InlineData("/p/shop/", "/p/shop/A.sql", "/p/shop/Products/GetAll.sql")]
    [InlineData("/p/shop/db/", "/p/shop/db/Ping.sql", "/p/shop/db/Products/GetAll.sql")]
    [InlineData("/p/shop/db/", "/p/shop/db/Products/GetAll.sql", "/p/shop/db/Orders/Get.sql")]
    [InlineData("C:/p/shop/", @"C:\p\shop\Products\GetAll.sql")]
    public void ComputeCommonDirectoryPrefix_WithProjectDir(string expected, params string[] paths)
        => Assert.Equal(expected, JauntyQGenerator.ComputeCommonDirectoryPrefix(ImmutableArray.Create(paths),
            paths[0].StartsWith("C:") ? @"C:\p\shop\" : "/p/shop/"));
}
