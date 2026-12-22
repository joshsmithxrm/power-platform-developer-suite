/**
 * What each of the Plugins panel's writes asks, sends and reports. One case per message: the switch
 * is exhaustive, and each daemon method takes exactly its own parameters, so a message, a form or a
 * method that changes alone fails the type check.
 */
import type { DaemonClient } from '../daemonClient.js';
import type { PluginsRegisterImageParams, PluginsRegisterStepParams, PluginsUpdateImageParams, PluginsUpdateStepParams } from '../types.js';

import { writeFailure } from './pluginFailures.js';
import { assertNever } from './webview/shared/assert-never.js';
import type {
    EndpointChanges, EndpointRegistration, ImageChanges, ImageRegistration, PluginDetailTarget, PluginWrite,
    StepChanges, StepHandler, StepRegistration,
} from './webview/shared/plugin-messages.js';
import { serviceEndpointNodeId } from './webview/shared/plugin-nodes.js';
import { serviceEndpointRegisterParams, serviceEndpointUpdateParams } from './webview/shared/service-endpoint-form.js';

export interface WritePlan {
    /** What the confirmation asks; the panel adds the environment and profile. */
    question: string;
    /** Something to know before confirming, shown under the question. */
    remark?: string;
    confirmLabel: string;
    progress: string;
    /** Sends the write to `target` and returns the tree node to show afterwards, with anything the person has to know. */
    send(target: PluginDetailTarget): Promise<string | { nodeId: string; notice: string }>;
}

/** A write that cannot be offered for confirmation. */
class WriteRefusal extends Error {}

function registerStepParams(handler: StepHandler, step: StepRegistration): PluginsRegisterStepParams {
    return { ...step, eventHandlerId: handler.id, eventHandlerType: handler.type };
}

function updateStepParams({ executionOrder, ...changes }: StepChanges): PluginsUpdateStepParams {
    return executionOrder === undefined ? changes : { ...changes, rank: executionOrder };
}

function registerImageParams(stepId: string, image: ImageRegistration): PluginsRegisterImageParams {
    return { ...image, stepId };
}

function updateImageParams({ attributes, ...changes }: ImageChanges): PluginsUpdateImageParams {
    return attributes === undefined ? changes : { ...changes, imageAttributes: attributes };
}

function endpointLabel(endpoint: EndpointRegistration | EndpointChanges): string {
    return endpoint.kind === 'webhook' ? 'webhook' : 'service endpoint';
}

/** Reads the record an upload replaces, to name it. The upload itself goes to that id, never to a name. */
async function uploadedRecordName(daemon: DaemonClient, type: 'assembly' | 'package', id: string, target: PluginDetailTarget): Promise<string> {
    const found = await daemon.pluginsGet(type, id, target.environmentUrl, target.profileName);
    const record = type === 'assembly' ? found.assembly : found.package;
    const name = record?.['name'];
    if (typeof name !== 'string' || !name) throw new WriteRefusal(`Select the ${type} in the tree first.`);
    if (type === 'assembly' && record?.['packageId']) {
        throw new WriteRefusal(`Assembly "${name}" belongs to a plug-in package. Select the package and use Update Package Binary instead.`);
    }
    return name;
}

function leftOut(fileName: string, typeNames: readonly string[]): string {
    return `The assembly in "${fileName}" is registered without these classes: ${typeNames.join(', ')}. `
        + 'Their base class is in an assembly that is not in the file, so PPDS cannot tell whether they are plug-ins. '
        + 'For a plug-in, use a plug-in package that contains that assembly.';
}

/** Prepares a write. An upload reads its record from `target` first; no other write sends anything yet. */
export async function planWrite(write: PluginWrite, daemon: DaemonClient, target: PluginDetailTarget): Promise<WritePlan> {
    switch (write.command) {
        case 'registerStep': {
            const { handler, step } = write;
            const table = step.entity === 'none' ? '' : ` of ${step.entity}`;
            return {
                question: `Register a new step for ${step.message}${table}?`,
                confirmLabel: 'Register',
                progress: 'Registering step...',
                send: async ({ environmentUrl, profileName }): Promise<string> =>
                    (await daemon.pluginsRegisterStep(registerStepParams(handler, step), environmentUrl, profileName, environmentUrl)).id,
            };
        }
        case 'updateStep': {
            const { id, changes } = write;
            return {
                question: `Update step "${write.currentName}"?`,
                confirmLabel: 'Update',
                progress: 'Updating step...',
                send: async ({ environmentUrl, profileName }): Promise<string> => {
                    await daemon.pluginsUpdateStep(id, updateStepParams(changes), environmentUrl, profileName, environmentUrl);
                    return id;
                },
            };
        }
        case 'registerImage': {
            const { stepId, image } = write;
            return {
                question: `Register a new image "${image.name}"?`,
                confirmLabel: 'Register',
                progress: 'Registering image...',
                send: async ({ environmentUrl, profileName }): Promise<string> =>
                    (await daemon.pluginsRegisterImage(registerImageParams(stepId, image), environmentUrl, profileName, environmentUrl)).id,
            };
        }
        case 'updateImage': {
            const { id, changes } = write;
            return {
                question: `Update image "${write.currentName}"?`,
                confirmLabel: 'Update',
                progress: 'Updating image...',
                send: async ({ environmentUrl, profileName }): Promise<string> => {
                    await daemon.pluginsUpdateImage(id, updateImageParams(changes), environmentUrl, profileName, environmentUrl);
                    return id;
                },
            };
        }
        case 'registerAssembly': {
            const { fileName, content } = write;
            return {
                question: `Register the assembly in "${fileName}", with every plug-in class in it?`,
                confirmLabel: 'Register',
                progress: 'Registering assembly...',
                send: async ({ environmentUrl, profileName }): Promise<string | { nodeId: string; notice: string }> => {
                    const { id, unclassifiedTypeNames } = await daemon.pluginsRegisterNewAssembly(content, environmentUrl, profileName, environmentUrl);
                    return unclassifiedTypeNames.length === 0 ? id : { nodeId: id, notice: leftOut(fileName, unclassifiedTypeNames) };
                },
            };
        }
        case 'registerPackage': {
            const { fileName, content, solutionName } = write;
            // Asked for first, because the person has to see the name before they confirm it.
            const { registeredName, underOtherPublishers: others } = await daemon.pluginsResolveNewPackage(content, solutionName, target.environmentUrl, target.profileName);
            const names = others.map(name => `"${name}"`).join(', ');
            return {
                question: `Register "${fileName}" in solution "${solutionName}" under the permanent name "${registeredName}"?`,
                remark: others.length === 0 ? undefined : `${names} ${others.length === 1 ? 'is' : 'are'} already registered. This adds another package next to ${others.length === 1 ? 'it' : 'them'}.`,
                confirmLabel: 'Register',
                progress: `Registering package ${registeredName}...`,
                send: async ({ environmentUrl, profileName }): Promise<string | { nodeId: string; notice: string }> => {
                    const { id, pluginTypeCount, readBackProblem } =
                        await daemon.pluginsRegisterNewPackage(content, solutionName, registeredName, environmentUrl, profileName, environmentUrl);
                    if (readBackProblem) {
                        return { nodeId: id, notice: `Package "${registeredName}" was created, but it could not be checked afterwards: ${writeFailure(readBackProblem)}` };
                    }
                    return pluginTypeCount !== 0 ? id : {
                        nodeId: id,
                        notice: `Package "${registeredName}" is registered, but it has no plug-in types, so no step can be registered on it. `
                            + 'Check that the .nupkg file contains the plug-in assembly.',
                    };
                },
            };
        }
        case 'updateAssemblyContent': {
            const { id, content } = write;
            const name = await uploadedRecordName(daemon, 'assembly', id, target);
            return {
                question: `Upload "${write.fileName}" as the new content of assembly "${name}"?`,
                confirmLabel: 'Upload',
                progress: `Updating assembly ${name}...`,
                send: async ({ environmentUrl, profileName }): Promise<string> =>
                    (await daemon.pluginsRegisterAssembly({ id }, content, undefined, environmentUrl, profileName, environmentUrl)).id,
            };
        }
        case 'updatePackageContent': {
            const { id, content } = write;
            const name = await uploadedRecordName(daemon, 'package', id, target);
            return {
                question: `Upload "${write.fileName}" as the new content of package "${name}"?`,
                confirmLabel: 'Upload',
                progress: `Updating package ${name}...`,
                send: async ({ environmentUrl, profileName }): Promise<string> =>
                    (await daemon.pluginsRegisterPackage({ id }, content, undefined, environmentUrl, profileName, environmentUrl)).id,
            };
        }
        case 'registerServiceEndpoint': {
            const label = endpointLabel(write.endpoint);
            const params = serviceEndpointRegisterParams(write.endpoint);
            return {
                question: `Register a new ${label} "${write.endpoint.name}"?`,
                confirmLabel: 'Register',
                progress: `Registering ${label}...`,
                send: async ({ environmentUrl, profileName }): Promise<string> =>
                    serviceEndpointNodeId((await daemon.serviceEndpointsRegister(params, environmentUrl, profileName, environmentUrl)).id),
            };
        }
        case 'updateServiceEndpoint': {
            const { id } = write;
            const label = endpointLabel(write.changes);
            const params = serviceEndpointUpdateParams(write.changes);
            return {
                question: `Update ${label} "${write.currentName}"?`,
                confirmLabel: 'Update',
                progress: `Updating ${label}...`,
                send: async ({ environmentUrl, profileName }): Promise<string> => {
                    await daemon.serviceEndpointsUpdate(id, params, environmentUrl, profileName, environmentUrl);
                    return serviceEndpointNodeId(id);
                },
            };
        }
        default:
            return assertNever(write);
    }
}
