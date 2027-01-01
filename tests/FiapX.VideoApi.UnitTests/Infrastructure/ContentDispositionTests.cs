using FiapX.VideoApi.Infrastructure.Storage;

namespace FiapX.VideoApi.UnitTests.Infrastructure;

public sealed class ContentDispositionTests
{
    [Theory]
    [InlineData("frames-aula.zip", "attachment; filename=\"frames-aula.zip\"; filename*=UTF-8''frames-aula.zip")]
    [InlineData("frames-Aula 01.zip", "attachment; filename=\"frames-Aula 01.zip\"; filename*=UTF-8''frames-Aula%2001.zip")]
    [InlineData("frames-Ação.zip", "attachment; filename=\"frames-A__o.zip\"; filename*=UTF-8''frames-A%C3%A7%C3%A3o.zip")]
    [InlineData("frames-a\"b\\c.zip", "attachment; filename=\"frames-a_b_c.zip\"; filename*=UTF-8''frames-a%22b%5Cc.zip")]
    public void Keeps_an_ascii_fallback_and_the_utf8_name(string fileName, string expected) =>
        S3UploadUrlSigner.ContentDisposition(fileName).ShouldBe(expected);
}
