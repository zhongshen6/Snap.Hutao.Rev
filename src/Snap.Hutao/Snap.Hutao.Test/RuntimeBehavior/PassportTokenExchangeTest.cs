// Copyright (c) DGP Studio. All rights reserved.
// Licensed under the MIT license.

using Snap.Hutao.Web.Hoyolab.Passport;
using System.Text.Encodings.Web;

namespace Snap.Hutao.Test.RuntimeBehavior;

[TestClass]
public class PassportTokenExchangeTest
{
    [TestMethod]
    public void RequestUsesNumericTokenTypesAndRoundTripsEscapedToken()
    {
        PassportTokenExchange.Request request = new(PassportTokenExchange.TokenKind.CookieToken,
            new("v2_test<>&='", PassportTokenExchange.TokenKind.SToken), "test-mid");
        string body = PassportTokenExchange.SerializeBody(request, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        // Passport signs the precise bytes sent, including lowercase HTML escapes.
        Assert.AreEqual("{\"dst_token_type\":4,\"src_token\":{\"token\":\"v2_test\\u003c\\u003e\\u0026\\u003d\\u0027\",\"token_type\":1},\"mid\":\"test-mid\"}", body);
        Assert.AreEqual(request, JsonSerializer.Deserialize<PassportTokenExchange.Request>(body));
    }

    [TestMethod]
    [DataRow("{\"token\":{\"token\":\"v2_test\",\"token_type\":4},\"user_info\":{\"aid\":123}}", true)]
    [DataRow("{\"token\":{\"token\":\"v2_test\",\"token_type\":\"4\"},\"user_info\":{\"uid\":\"123\"}}", true)]
    [DataRow("{\"token\":{\"token\":\"v2_test\"}}", true)]
    [DataRow("{\"token\":{\"token\":\"v2_test\",\"token_type\":2}}", false)]
    [DataRow("{\"token\":{\"token\":\"v2_test\"},\"user_info\":{\"aid\":999}}", false)]
    [DataRow("{\"token\":{\"token\":\" \"}}", false)]
    [DataRow("{}", false)]
    public void RejectsWrongAccountTokenTypeOrEmptyCredential(string json, bool expected)
    {
        // Never install a returned credential belonging to another account or purpose.
        PassportTokenExchange.Result result = JsonSerializer.Deserialize<PassportTokenExchange.Result>(json)!;
        Assert.AreEqual(expected, result.Matches(PassportTokenExchange.TokenKind.CookieToken, "123"));
    }
}
