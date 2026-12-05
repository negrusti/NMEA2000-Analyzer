using System.IO;
using System.Text;
using Renci.SshNet;

namespace NMEA2000Analyzer;

// Reads stderr from the moment an exec starts. Only a real sudo prompt permits password input.
internal sealed class SshCommandExecution
{
    internal const string PasswordPrompt = "[NMEA2000_SUDO_PASSWORD]";
    private readonly SshCommand _command;
    private readonly byte[]? _passwordInput;
    private readonly StringBuilder _error = new();
    private bool _passwordSent;
    private Stream? _input;

    private SshCommandExecution(SshCommand command, byte[]? passwordInput, CancellationToken token)
    {
        _command = command;
        _passwordInput = passwordInput;
        var execution = command.ExecuteAsync(token);
        var errors = Task.Run(ReadErrors);
        Completion = CompleteAsync(execution, errors);
    }

    public Task Completion { get; }
    public string Error => _error.ToString().Trim();

    public static SshCommandExecution Start(SshCommand command, byte[]? passwordInput, CancellationToken token) =>
        new(command, passwordInput, token);

    private static async Task CompleteAsync(Task execution, Task errors)
    {
        // The streams are completed by SSH.NET when execution ends, so stderr can be drained fully.
        try { await execution.ConfigureAwait(false); }
        finally { await errors.ConfigureAwait(false); }
    }

    private void ReadErrors()
    {
        try
        {
            using var reader = new StreamReader(_command.ExtendedOutputStream, Encoding.UTF8, true, 1024, leaveOpen: true);
            var buffer = new char[1024];
            string pending = "";
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (_passwordInput == null)
                {
                    AppendError(new string(buffer, 0, count));
                    continue;
                }

                pending += new string(buffer, 0, count);
                int promptIndex;
                while ((promptIndex = pending.IndexOf(PasswordPrompt, StringComparison.Ordinal)) >= 0)
                {
                    AppendError(pending[..promptIndex]);
                    pending = pending[(promptIndex + PasswordPrompt.Length)..];
                    if (!_passwordSent)
                    {
                        _passwordSent = true;
                        _input = _command.CreateInputStream();
                        _input.Write(_passwordInput);
                        _input.Flush();
                        // The command owns this stream. Do not send EOF while the remote command
                        // may be exiting: a fast cansend can close its channel before EOF arrives.
                    }
                    else
                    {
                        // Do not retry the same rejected password indefinitely. EOF makes sudo exit.
                        _input?.Dispose();
                    }
                }

                // Keep enough suffix to recognize a prompt split across arbitrary SSH packets.
                int keep = Math.Min(pending.Length, PasswordPrompt.Length - 1);
                AppendError(pending[..(pending.Length - keep)]);
                pending = pending[(pending.Length - keep)..];
            }
            AppendError(pending);
        }
        catch
        {
            // An authentication-input/reader failure must unblock execution rather than leave sudo waiting.
            try { _command.CancelAsync(millisecondsTimeout: 500); }
            catch (Exception) { }
            throw;
        }
    }

    private void AppendError(string value)
    {
        _error.Append(value);
        if (_error.Length > 4096) _error.Remove(0, _error.Length - 4096);
    }
}
