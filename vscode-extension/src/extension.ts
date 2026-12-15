import * as path from 'node:path';
import * as vscode from 'vscode';
import {
    LanguageClient,
    LanguageClientOptions,
    ServerOptions,
    TransportKind
} from 'vscode-languageclient/node';

let client: LanguageClient | undefined;
let outputChannel: vscode.OutputChannel | undefined;

export async function activate(context: vscode.ExtensionContext): Promise<void> {
    outputChannel = vscode.window.createOutputChannel('SharpThon');
    context.subscriptions.push(outputChannel);

    context.subscriptions.push(
        vscode.commands.registerCommand('sharpthon.restartLanguageServer', async () => {
            if (!client)
                return;

            try {
                await client.stop();
                await startLanguageClient();
                outputChannel?.appendLine('Language Server restarted.');
            } catch (error) {
                reportStartupError(error);
            }
        }),
        vscode.commands.registerCommand('sharpthon.showLanguageServerOutput', () => {
            outputChannel?.show(true);
        })
    );

    const clientOptions: LanguageClientOptions = {
        documentSelector: [
            { scheme: 'file', language: 'sharpthon', pattern: '**/*.spy' }
        ],
        synchronize: { configurationSection: 'sharpthon' }
    };

    client = new LanguageClient(
        'sharpthonLanguageServer',
        'SharpThon Language Server',
        createServerOptions(context),
        clientOptions
    );

    await startLanguageClient();
}

export async function deactivate(): Promise<void> {
    await client?.stop();
    client = undefined;
}

async function startLanguageClient(): Promise<void> {
    if (!client)
        return;

    outputChannel?.appendLine('Starting SharpThon Language Server...');
    try {
        await client.start();
        outputChannel?.appendLine('SharpThon Language Server is ready.');
    } catch (error) {
        reportStartupError(error);
        throw error;
    }
}

function reportStartupError(error: unknown): void {
    const message = error instanceof Error
        ? error.stack ?? error.message
        : String(error);

    outputChannel?.appendLine('[SharpThon] Language Server startup failed:');
    outputChannel?.appendLine(message);
    outputChannel?.show(true);

    void vscode.window.showErrorMessage(
        'SharpThon Language Server failed to start. See the SharpThon output channel for details.'
    );
}

function createServerOptions(context: vscode.ExtensionContext): ServerOptions {
    const configuredPath = vscode.workspace
        .getConfiguration('sharpthon.server')
        .get<string>('path', '')
        .trim();

    if (configuredPath) {
        const serverPath = resolvePath(configuredPath);
        if (serverPath.endsWith('.dll')) {
            return {
                command: 'dotnet',
                args: [serverPath],
                transport: TransportKind.stdio
            };
        }

        return { command: serverPath, transport: TransportKind.stdio };
    }

    const projectPath = context.asAbsolutePath(
        path.join('..', 'sharpton_cs', 'SharpThon.LSP', 'SharpThon.LSP.csproj')
    );

    return {
        command: 'dotnet',
        args: ['run', '--project', projectPath, '--no-launch-profile'],
        transport: TransportKind.stdio
    };
}

function resolvePath(configuredPath: string): string {
    if (path.isAbsolute(configuredPath))
        return configuredPath;

    const workspaceFolder = vscode.workspace.workspaceFolders?.[0];
    return workspaceFolder
        ? path.join(workspaceFolder.uri.fsPath, configuredPath)
        : configuredPath;
}
