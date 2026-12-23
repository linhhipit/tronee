using Tronee.Api.Features.Files;

namespace Tronee.UnitTests.Files;

// Expected signatures are published by AWS: the Signature Version 4 test suite and the Amazon S3 header examples.
public sealed class AwsSignatureV4Tests
{
    // The key ID is not signed, so a placeholder replaces the published one, which secret scanners report.
    private const string S3Key = "S3EXAMPLE";
    private const string S3Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

    [Fact]
    public void MatchesTheTestSuiteVanillaRequest() => Assert.Equal(
        "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request,SignedHeaders=host;x-amz-date," +
        "Signature=5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31",
        AwsSignatureV4.Authorization("GET", "/", new Dictionary<string, string>
        {
            ["Host"] = "example.amazonaws.com",
            ["X-Amz-Date"] = "20150830T123600Z"
        }, AwsSignatureV4.Hash([]), "us-east-1", "service", "AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"));

    [Fact]
    public void MatchesTheS3GetObjectExample()
    {
        var hash = AwsSignatureV4.Hash([]);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", hash);
        var authorization = AwsSignatureV4.Authorization("GET", AwsSignatureV4.EncodePath("/test.txt"), new Dictionary<string, string>
        {
            ["Host"] = "examplebucket.s3.amazonaws.com",
            ["Range"] = "bytes=0-9",
            ["x-amz-content-sha256"] = hash,
            ["x-amz-date"] = "20130524T000000Z"
        }, hash, "us-east-1", "s3", S3Key, S3Secret);
        Assert.EndsWith("Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41", authorization);
    }

    [Fact]
    public void MatchesTheS3PutObjectExample()
    {
        var hash = AwsSignatureV4.Hash("Welcome to Amazon S3."u8);
        var authorization = AwsSignatureV4.Authorization("PUT", AwsSignatureV4.EncodePath("/test$file.text"), new Dictionary<string, string>
        {
            ["Date"] = "Fri, 24 May 2013 00:00:00 GMT",
            ["Host"] = "examplebucket.s3.amazonaws.com",
            ["x-amz-content-sha256"] = hash,
            ["x-amz-date"] = AwsSignatureV4.Timestamp(new(2013, 5, 24, 0, 0, 0, TimeSpan.Zero)),
            ["x-amz-storage-class"] = "REDUCED_REDUNDANCY"
        }, hash, "us-east-1", "s3", S3Key, S3Secret);
        Assert.EndsWith("SignedHeaders=date;host;x-amz-content-sha256;x-amz-date;x-amz-storage-class," +
            "Signature=98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd", authorization);
    }
}
