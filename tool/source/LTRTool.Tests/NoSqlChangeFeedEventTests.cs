using System.Text.Json;

namespace CosmosLab.LTRTool.Tests;

[TestClass]
public sealed class NoSqlChangeFeedEventTests
{
    [TestMethod]
    public void ParsesCreateReplaceAndDeleteEvents()
    {
        var create = Parse("""
            {
              "current":{"id":"a","pk":"p","value":1},
              "metadata":{"operationType":"create","lsn":12,"crts":34}
            }
            """);

        Assert.AreEqual(NoSqlChangeFeedOperation.Create, create.OperationType);
        Assert.AreEqual("a", create.Current!.Value.GetProperty("id").GetString());
        Assert.IsNull(create.Id);
        Assert.IsNull(create.PartitionKey);

        var replace = Parse("""
            {
              "current":{"id":"a","pk":"p","value":2},
              "previous":{"id":"a","pk":"p","value":1},
              "metadata":{
                "operationType":"replace",
                "lsn":13,
                "previousImageLSN":12
              }
            }
            """);

        Assert.AreEqual(NoSqlChangeFeedOperation.Replace, replace.OperationType);
        Assert.AreEqual(1, replace.Previous!.Value.GetProperty("value").GetInt32());

        var delete = Parse("""
            {
              "metadata":{
                "operationType":"delete",
                "lsn":14,
                "previousImageLSN":13,
                "timeToLiveExpired":true,
                "id":"a",
                "partitionKey":{"pk":"p"}
              }
            }
            """);

        Assert.AreEqual(NoSqlChangeFeedOperation.Delete, delete.OperationType);
        Assert.AreEqual("a", delete.Id);
        Assert.AreEqual("p", delete.PartitionKey!.Value.GetProperty("pk").GetString());
        Assert.IsTrue(delete.IsTimeToLiveExpired);
        Assert.IsNull(delete.Current);
    }

    [TestMethod]
    public void RejectsDeleteEventsWithoutCompleteIdentity()
    {
        Assert.Throws<InvalidDataException>(() => Parse("""
            {"metadata":{"operationType":"delete","partitionKey":{"pk":"p"}}}
            """));
        Assert.Throws<InvalidDataException>(() => Parse("""
            {"metadata":{"operationType":"delete","id":"a"}}
            """));
    }

    [TestMethod]
    public void RejectsWritesWithoutCurrentItemsAndUnknownOperations()
    {
        Assert.Throws<InvalidDataException>(() => Parse("""
            {"metadata":{"operationType":"replace","lsn":1}}
            """));
        Assert.Throws<InvalidDataException>(() => Parse("""
            {"current":{"id":"a"},"metadata":{"operationType":"merge","lsn":1}}
            """));
        Assert.Throws<InvalidDataException>(() => Parse("""
            {"current":{"id":"a"},"metadata":{}}
            """));
    }

    private static NoSqlChangeFeedEvent Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return NoSqlChangeFeedEvent.Parse(document.RootElement);
    }
}
