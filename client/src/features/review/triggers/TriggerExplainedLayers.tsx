import { Text } from '@mantine/core'
import type { TriggerExplanation, TriggerPathBehavior, TriggerRule, TriggerRuleSettings } from '../../../api/reviewEngine'
import { TriggerLayerTable, type TriggerLayerRow } from './TriggerLayerTable'
import { sameLayer, settingText, withoutAlias } from './triggerRuleFields'
import { ruleOrigin } from './useTriggerPolicy'

/** Explain's settings for one PR: what every layer that applies to it says, and what counts. */
export function TriggerExplainedLayers({ result, layers: rules }: { result: TriggerExplanation; layers: TriggerRule[] }) {
  const layers = rules.map(withoutAlias)
  const paused = result.overrides?.some((item) => item.pr != null && !item.removedAt && item.fields.includes('updates'))
  const rows = Object.entries(result.provenance).map(([field, origin]): TriggerLayerRow => {
    const key = field as keyof TriggerRuleSettings
    const file = result.decidingFiles?.[field as TriggerPathBehavior]
    // A layer's Files and owners entries can decide a setting for the PR's files, whatever its plain value is.
    const byFile = !!result.files?.length && origin.source !== 'default'
      && JSON.stringify(layers.find((layer) => sameLayer(origin, layer.origin))?.settings[key] ?? null) !== JSON.stringify(result.effective[key] ?? null)
    const pausedHere = key === 'updates' && paused
    return {
      key, winner: byFile || pausedHere ? undefined : origin, lock: result.locks?.[key], result: settingText(key, result.effective),
      note: (pausedHere || byFile || file) && (
        <Text size="xs" c="dimmed">
          {pausedHere ? 'Paused on this PR' : <>{byFile && `Files and owners of ${ruleOrigin(origin)}`}{byFile && file && ' · '}{file && `for ${file}`}</>}
        </Text>
      ),
    }
  })
  return <TriggerLayerTable layers={layers} rows={rows}
    hint="Each layer overrides the ones to its left, unless one of them locks the setting. Only layers that set something are shown." />
}
