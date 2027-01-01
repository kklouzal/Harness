internal sealed partial class MemoryStore
{
    /// <summary>
    /// The vector of a search that a person sent in the web app, within memory_search's time for one. Null without a usable
    /// provider: the same search then goes by words, and nothing is reported as failed.
    /// </summary>
    internal async Task<QueryEmbedding?> TryEmbedSearchAsync(Guid ownerUserId, string query, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await EmbedQueryAsync(ownerUserId, query, MemoryTools.SearchEmbeddingBudget, cancellationToken);
        }
        catch (ConversationRecallUnavailableException exception)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(exception.InnerException, "A search in the web app goes by words: the query could not be embedded");
            return null;
        }
    }
}
