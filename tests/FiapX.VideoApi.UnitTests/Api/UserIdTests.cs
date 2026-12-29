using System.Security.Claims;
using FiapX.VideoApi.Api.Videos;

namespace FiapX.VideoApi.UnitTests.Api;

public sealed class UserIdTests
{
    private static ClaimsPrincipal With(params Claim[] claims) => new(new ClaimsIdentity(claims, "Bearer"));

    [Fact]
    public void Reads_the_user_id_from_the_sub_claim()
    {
        var id = Guid.Parse("01936f50-0000-7000-8000-000000000042");

        With(new Claim("sub", id.ToString())).UserId().ShouldBe(id);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void A_sub_that_is_not_a_user_id_gives_no_user(string sub) =>
        With(new Claim("sub", sub)).UserId().ShouldBeNull();

    [Fact]
    public void A_token_without_sub_gives_no_user() =>
        With(new Claim("email", "ana@example.com")).UserId().ShouldBeNull();
}
