using System.Threading.Channels;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Npgsql;
using NpgsqlTypes;

internal sealed record AccountMailSettingsView(bool Configured, string? Host, int? Port, string? Username, bool HasPassword, string? FromAddress);

internal abstract record AccountMailMessage(string To, string Capability);
internal sealed record PasswordResetMail(string To, string Capability) : AccountMailMessage(To, Capability);
internal sealed record EmailVerificationMail(string To, string Capability) : AccountMailMessage(To, Capability);

/// <summary>
/// Optional administrator-configured SMTP for account recovery, through an external service with verified
/// TLS. Messages go through a bounded queue so a public response never waits on delivery. Without settings
/// the self-service forgot-password feature is simply absent.
/// </summary>
internal sealed class AccountMailService(
    IConfiguration configuration, CredentialProtector protector, AccountLinks links, ILogger<AccountMailService> logger) : BackgroundService
{
    private const string PasswordContext = "harness:account-mail-password:v1";
    internal const int MaximumPasswordBytes = 4096;
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
    private readonly Channel<AccountMailMessage> _queue = Channel.CreateBounded<AccountMailMessage>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    internal async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM account_mail_settings)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<AccountMailSettingsView> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT host, port, username, protected_password IS NOT NULL, from_address FROM account_mail_settings", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AccountMailSettingsView(true, reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3), reader.GetString(4))
            : new AccountMailSettingsView(false, null, null, null, false, null);
    }

    internal async Task SaveSettingsAsync(Guid actor, string host, int port, string? username, string? password, string fromAddress, CancellationToken cancellationToken)
    {
        // Without a usable credential key this throws CredentialProtectionException, which names the setting.
        byte[]? protectedPassword = null;
        if (!string.IsNullOrEmpty(password))
        {
            var plaintext = System.Text.Encoding.UTF8.GetBytes(password);
            try { protectedPassword = protector.Protect(plaintext, PasswordContext); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext); }
        }
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO account_mail_settings (singleton, host, port, username, protected_password, from_address, updated_by, updated_at)
            VALUES (TRUE, @host, @port, @username, @password, @from, @actor, clock_timestamp())
            ON CONFLICT (singleton) DO UPDATE SET host=EXCLUDED.host, port=EXCLUDED.port, username=EXCLUDED.username,
                protected_password=COALESCE(EXCLUDED.protected_password, account_mail_settings.protected_password),
                from_address=EXCLUDED.from_address, updated_by=EXCLUDED.updated_by, updated_at=EXCLUDED.updated_at
            """, connection, transaction);
        command.Parameters.AddWithValue("host", host);
        command.Parameters.AddWithValue("port", port);
        command.Parameters.Add("username", NpgsqlDbType.Text).Value = string.IsNullOrWhiteSpace(username) ? DBNull.Value : username;
        command.Parameters.Add("password", NpgsqlDbType.Bytea).Value = (object?)protectedPassword ?? DBNull.Value;
        command.Parameters.AddWithValue("from", fromAddress);
        command.Parameters.AddWithValue("actor", actor);
        await command.ExecuteNonQueryAsync(cancellationToken);
        // Spec 20.1 audits service changes; the record names the change, never a setting's value.
        await AccountStore.AuditAsync(connection, transaction, actor, "mail.settings.save", null, "mail", "applied",
            new { passwordReplaced = protectedPassword is not null }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task ClearSettingsAsync(Guid actor, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM account_mail_settings", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AccountStore.AuditAsync(connection, transaction, actor, "mail.settings.clear", null, "mail", "applied", null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal void QueuePasswordReset(string to, string capability) => Queue(new PasswordResetMail(to, capability));

    internal void QueueEmailVerification(string to, string capability) => Queue(new EmailVerificationMail(to, capability));

    private void Queue(AccountMailMessage message)
    {
        if (!_queue.Writer.TryWrite(message) && logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning("Account mail queue is full; a recovery message was dropped.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await SendAsync(message, deadline.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Never the address, link or body: those are credentials.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Account mail delivery failed: {Reason}", exception.GetType().Name);
            }
        }
    }

    private async Task SendAsync(AccountMailMessage message, CancellationToken cancellationToken)
    {
        var (subject, body) = message switch
        {
            PasswordResetMail => ("Reset your Harness password",
                $"Use this link within 30 minutes to choose a new password:\n\n{await links.PasswordResetAsync(message.Capability, cancellationToken)}\n\nIf you did not ask for this, you can ignore this message."),
            _ => ("Confirm your Harness recovery address",
                $"Use this link within 24 hours to confirm this address for account recovery:\n\n{await links.EmailVerificationAsync(message.Capability, cancellationToken)}")
        };
        await DeliverAsync(message.To, subject, body, cancellationToken);
    }

    /// <summary>
    /// Sends one message that carries no link, through the saved settings, and waits for the server's answer: the only way an
    /// Administrator learns whether recovery mail can be delivered, since real recovery mail is sent after its response and a
    /// failure is only logged. Returns null when the server accepted it, else why not, for an Administrator to read.
    /// </summary>
    internal async Task<string?> SendTestAsync(string to, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TestDeadline);
        try
        {
            await DeliverAsync(to, "Harness test message",
                "This Harness can send account recovery mail through the SMTP settings an Administrator saved.\n\nNothing needs to be done with this message.",
                deadline.Token);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"The mail server did not finish within {TestDeadline.TotalSeconds:0} seconds.";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return DescribeFailure(exception);
        }
    }

    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(30);

    /// <summary>What went wrong, by stage, with the server's own bounded answer where it gave one. Never a credential.</summary>
    internal static string DescribeFailure(Exception exception)
    {
        var stage = exception switch
        {
            AuthenticationException => "The mail server refused the username and password",
            // Revocation is checked too (MailKit's default): a private CA's certificate must name a CRL or OCSP responder
            // this server can reach, or the handshake fails although the CA itself is trusted.
            SslHandshakeException => "A secure connection could not be established (the port must offer TLS on 465 or STARTTLS otherwise, and the server's certificate must be trusted here and name a revocation list or OCSP responder this server can reach)",
            SmtpCommandException => "The mail server refused the message",
            SmtpProtocolException or MailKit.ProtocolException => "The mail server did not answer as an SMTP server",
            System.Net.Sockets.SocketException or IOException => "The mail server could not be reached",
            NotSupportedException => "The mail server does not offer what these settings need (STARTTLS or sign-in)",
            CredentialProtectionException => "The saved SMTP password could not be read",
            MimeKit.ParseException or FormatException => "An address is not valid",
            _ => "The message could not be sent"
        };
        // Line breaks become spaces (MailKit's certificate failures list their reasons on separate lines), runs of them one.
        var flattened = string.Join(' ', new string(exception.Message.Select(character => char.IsControl(character) ? ' ' : character).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // A reason MailKit lists twice (a chain element's revocation statuses share one text) is said once.
        var items = flattened.Split('•', StringSplitOptions.TrimEntries);
        flattened = string.Join(" • ", items.Where((item, index) => index == 0 || item.Length > 0 && Array.IndexOf(items, item, 1) == index));
        var detail = flattened.Length > 400 ? flattened[..400] : flattened;
        return detail.Length == 0 ? $"{stage}." : $"{stage}: {detail.TrimEnd('.')}.";
    }

    private async Task DeliverAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        string host, from;
        int port;
        string? username, password;
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            await using var command = new NpgsqlCommand("SELECT host, port, username, protected_password, from_address FROM account_mail_settings", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Mail settings were removed.");
            host = reader.GetString(0);
            port = reader.GetInt32(1);
            username = reader.IsDBNull(2) ? null : reader.GetString(2);
            password = reader.IsDBNull(3) ? null : System.Text.Encoding.UTF8.GetString(protector.Unprotect(reader.GetFieldValue<byte[]>(3), PasswordContext, MaximumPasswordBytes));
            from = reader.GetString(4);
        }

        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(from));
        mime.To.Add(MailboxAddress.Parse(to));
        mime.Subject = subject;
        mime.Body = new TextPart("plain") { Text = body };
        using var client = new SmtpClient();
        // Implicit TLS on 465, required STARTTLS otherwise. Certificates verify against the system store.
        await client.ConnectAsync(host, port, port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, cancellationToken);
        if (username is not null) await client.AuthenticateAsync(username, password ?? "", cancellationToken);
        await client.SendAsync(mime, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }
}

/// <summary>One-time consumption of password-reset tokens and recovery-address verification.</summary>
internal sealed class AccountResetStore(IConfiguration configuration, TimeProvider timeProvider)
{
    private static readonly TimeSpan EmailVerificationLifetime = TimeSpan.FromHours(24);
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    /// <summary>
    /// Spends a verified reset token, sets the new password and ends every session, in one transaction under the account's row
    /// (spec 5.3, AC06): an abort or failure anywhere leaves the link unspent and the password unchanged. Only for the credentials
    /// the token was verified against, so a change since then refuses it.
    /// </summary>
    internal async Task<bool> CompleteResetAsync(Guid userId, string token, string verifiedStamp, string passwordHash, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var account = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@user AND state='active' FOR NO KEY UPDATE", connection, transaction))
        {
            account.Parameters.AddWithValue("user", userId);
            if (await account.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        await using (var consume = new NpgsqlCommand("""
            INSERT INTO password_reset_consumptions (token_hash, user_id) VALUES (@hash, @user)
            ON CONFLICT (token_hash) DO NOTHING
            """, connection, transaction))
        {
            consume.Parameters.AddWithValue("hash", AccountCapability.Hash(token));
            consume.Parameters.AddWithValue("user", userId);
            if (await consume.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var credentials = new NpgsqlCommand("""
            UPDATE user_credentials SET password_hash=@password, security_stamp=@next, access_failed_count=0, lockout_end=NULL
            WHERE user_id=@user AND security_stamp=@verified
            """, connection, transaction))
        {
            credentials.Parameters.AddWithValue("password", passwordHash);
            credentials.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            credentials.Parameters.AddWithValue("user", userId);
            credentials.Parameters.AddWithValue("verified", verifiedStamp);
            if (await credentials.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        await using (var revoke = new NpgsqlCommand(
            "UPDATE user_sessions SET revoked_at=clock_timestamp() WHERE user_id=@user AND revoked_at IS NULL", connection, transaction))
        {
            revoke.Parameters.AddWithValue("user", userId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    internal async Task<string?> BeginEmailChangeAsync(Guid userId, string email, CancellationToken cancellationToken)
    {
        var capability = AccountCapability.Create();
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Both issuing and confirming a link lock the account before taking verification row locks. A newer
        // issuance cannot miss an older one that is still committing, and account deletion takes the same order.
        await using (var owner = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@user AND state='active' FOR NO KEY UPDATE", connection, transaction))
        {
            owner.Parameters.AddWithValue("user", userId);
            if (await owner.ExecuteScalarAsync(cancellationToken) is null) return null;
        }
        await RetireEmailChangesAsync(connection, transaction, userId, cancellationToken);
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO account_email_verifications (token_hash, user_id, normalized_email, expires_at)
            VALUES (@hash, @user, @email, @expires)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("hash", AccountCapability.Hash(capability));
            insert.Parameters.AddWithValue("user", userId);
            insert.Parameters.AddWithValue("email", email);
            insert.Parameters.AddWithValue("expires", timeProvider.GetUtcNow() + EmailVerificationLifetime);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return capability;
    }

    // Changing the address rotates the security stamp, which invalidates reset tokens sent to the old address. Sessions that were
    // current move to the new stamp; a session an earlier change fenced stays fenced.
    internal async Task<bool> CompleteEmailChangeAsync(string capability, CancellationToken cancellationToken)
    {
        if (!AccountCapability.IsWellFormed(capability)) return false;
        var hash = AccountCapability.Hash(capability);
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Guid userId;
        await using (var owner = new NpgsqlCommand("""
            SELECT id FROM users
            WHERE state <> 'deleting' AND id = (
                SELECT user_id FROM account_email_verifications WHERE token_hash=@hash AND consumed_at IS NULL)
            FOR NO KEY UPDATE
            """, connection, transaction))
        {
            owner.Parameters.AddWithValue("hash", hash);
            if (await owner.ExecuteScalarAsync(cancellationToken) is not Guid id) return false;
            userId = id;
        }
        string email;
        await using (var claim = new NpgsqlCommand("""
            UPDATE account_email_verifications v SET consumed_at=clock_timestamp()
            WHERE v.token_hash=@hash AND v.user_id=@user AND v.consumed_at IS NULL AND v.expires_at>@now
              AND NOT EXISTS (
                  SELECT 1 FROM account_email_verifications newer
                  WHERE newer.user_id=v.user_id AND newer.consumed_at IS NULL
                    AND (newer.expires_at,newer.token_hash) > (v.expires_at,v.token_hash))
            RETURNING v.normalized_email
            """, connection, transaction))
        {
            claim.Parameters.AddWithValue("hash", hash);
            claim.Parameters.AddWithValue("user", userId);
            claim.Parameters.AddWithValue("now", timeProvider.GetUtcNow());
            if (await claim.ExecuteScalarAsync(cancellationToken) is not string claimedEmail) return false;
            email = claimedEmail;
        }
        // Earlier releases could leave multiple pending rows. Expiry follows issue order for the fixed link lifetime.
        await RetireEmailChangesAsync(connection, transaction, userId, cancellationToken);
        // A new concurrency stamp, so an account update read before this fails rather than writing the old address back.
        await using (var update = new NpgsqlCommand("""
            UPDATE users SET recovery_email=@email, normalized_recovery_email=lower(@email), recovery_email_confirmed=TRUE,
                concurrency_stamp=@next, updated_at=clock_timestamp()
            WHERE id=@user AND state NOT IN ('deleting')
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("email", email);
            update.Parameters.AddWithValue("next", Guid.NewGuid().ToString("N"));
            update.Parameters.AddWithValue("user", userId);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        string current;
        await using (var credentials = new NpgsqlCommand(
            "SELECT security_stamp FROM user_credentials WHERE user_id=@user FOR UPDATE", connection, transaction))
        {
            credentials.Parameters.AddWithValue("user", userId);
            current = (string)(await credentials.ExecuteScalarAsync(cancellationToken))!;
        }
        await using (var rotate = new NpgsqlCommand("""
            UPDATE user_sessions SET security_stamp=@stamp WHERE user_id=@user AND revoked_at IS NULL AND security_stamp=@current;
            UPDATE user_credentials SET security_stamp=@stamp WHERE user_id=@user
            """, connection, transaction))
        {
            rotate.Parameters.AddWithValue("stamp", Guid.NewGuid().ToString("N"));
            rotate.Parameters.AddWithValue("user", userId);
            rotate.Parameters.AddWithValue("current", current);
            await rotate.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task RetireEmailChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, CancellationToken cancellationToken)
    {
        await using var retire = new NpgsqlCommand(
            "UPDATE account_email_verifications SET consumed_at=clock_timestamp() WHERE user_id=@user AND consumed_at IS NULL",
            connection, transaction);
        retire.Parameters.AddWithValue("user", owner);
        await retire.ExecuteNonQueryAsync(cancellationToken);
    }
}
