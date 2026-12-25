import { describe, expect, it } from 'vitest';

import { foldPlatformFrames, parseException } from '../../../panels/webview/shared/exception-text.js';

/** As Dataverse wrote it in December 2026: Windows line ends, no indent, and only frames of the platform. */
const FROM_DATAVERSE = [
    "System.ServiceModel.FaultException`1[Microsoft.Xrm.Sdk.OrganizationServiceFault]: ZIP code 00000 doesn't exist. Check the store's address.",
    'at Microsoft.Xrm.RemotePlugin.Grpc.SandboxFabricGrpcClient.ExecutePluginInternal(IRemotePluginRequest pluginRequest) +0x5d7',
    'at Microsoft.Xrm.RemotePlugin.Grpc.SandboxFabricGrpcClient.ExecutePlugin(IRemotePluginRequest pluginRequest) +0x327',
    'at Microsoft.Xrm.RemotePlugin.Client.SandboxFabricCodeUnit.ExecutePlugin() +0x10',
].join('\r\n');

describe('the exception of a trace', () => {
    it('reads the type, the message and the frames of what Dataverse writes', () => {
        const { type, fullType, message, stack } = parseException(FROM_DATAVERSE);
        expect(type).toBe('FaultException');
        expect(fullType).toBe('System.ServiceModel.FaultException`1[Microsoft.Xrm.Sdk.OrganizationServiceFault]');
        expect(message).toBe("ZIP code 00000 doesn't exist. Check the store's address.");
        expect(stack.map(line => line.kind)).toEqual(['platform', 'platform', 'platform']);
    });

    it('tells the frames of a plugin from those of the platform, and keeps a message of several lines', () => {
        const { type, message, stack } = parseException(
            'Contoso.StoreException: First.\nSecond: line.\n   at Contoso.Store.Execute() in Store.cs:line 4\n--- End of inner exception ---\n   at System.Foo.Bar()');
        expect(type).toBe('StoreException');
        expect(message).toBe('First.\nSecond: line.');
        expect(stack.map(line => line.kind)).toEqual(['own', 'text', 'platform']);
    });

    it.each(['Something failed: no type here', 'at first it worked', ''])('shows a text it does not recognise as it is: %s', text => {
        const { type, message, stack } = parseException(text);
        expect(type).toBeUndefined();
        expect([message, ...stack.map(line => line.text)].filter(Boolean).join('\n')).toBe(text);
    });

    it('folds runs of platform frames without losing or moving a line', () => {
        const stack = parseException('X.YException: a\nat System.A()\nat System.B()\nat System.C()\nat Contoso.D()\nat System.E()\nat System.F()').stack;
        const parts = foldPlatformFrames(stack);
        expect(parts.map(part => 'folded' in part ? part.folded.length : part.line.text)).toEqual([
            'at System.A()', 2, 'at Contoso.D()', 'at System.E()', 'at System.F()']);
        expect(parts.flatMap(part => 'folded' in part ? part.folded : [part.line])).toEqual(stack);
    });
});
