import type { CommandDef } from '../types';
import { ObjectDescriptionDialog } from '../../ui/object-description-dialog';
import { OptionsDialog } from '../../ui/options-dialog';

import { t } from '../../i18n/index.ts';
export const toolCommands: CommandDef[] = [
  {
    id: 'tool:object-descriptions',
    opensDialog: true,
    label: t('command.tool.objectDescriptions.label'),
    canExecute: (ctx) => ctx.hasDocument && ctx.isEditable,
    execute(services) {
      new ObjectDescriptionDialog(services).show();
    },
  },
  {
    id: 'tool:options',
    opensDialog: true,
    label: t('command.tool.options.label'),
    execute(services) {
      const dlg = new OptionsDialog(services.eventBus, () => {
        if (!services.wasm.pageCount) return [];
        return services.wasm.getDocumentFontCandidates();
      });
      dlg.show();
    },
  },
];
