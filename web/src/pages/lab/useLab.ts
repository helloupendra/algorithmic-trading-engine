/**
 * Strategy Lab — the query hooks. They live beside the pages rather than in
 * lib/queries.ts so the lab's code loads with the lab, not with the console.
 * Keys are rooted in 'lab', so a save or a run can refresh the whole module.
 */

import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  LAB_RUN_POLL_MS,
  isLabRunActive,
  labApi,
  type LabRun,
  type LabRunBody,
  type LabRunSummary,
  type LabSpec,
  type LabStrategyBody,
} from '../../lib/lab'

/** The runs list while one runs, and when nothing does. */
const RUNS_POLL_ACTIVE_MS = 3_000
const RUNS_POLL_IDLE_MS = 30_000

export function useLabStrategies() {
  return useQuery({ queryKey: ['lab', 'strategies'], queryFn: labApi.strategies, refetchInterval: RUNS_POLL_IDLE_MS })
}

/** One saved strategy; read once per visit, so a refetch never lands on top of the form being edited. */
export function useLabStrategy(id: number | null) {
  return useQuery({
    queryKey: ['lab', 'strategy', id],
    queryFn: () => labApi.strategy(id!),
    enabled: id != null,
    staleTime: Number.POSITIVE_INFINITY,
    refetchOnWindowFocus: false,
  })
}

/** Saves a strategy: a new one when there is no id yet, else the one with that id. Answers with the id. */
export function useSaveLabStrategy() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: async ({ id, body }: { id: number | null; body: LabStrategyBody }): Promise<number> => {
      if (id == null) return (await labApi.createStrategy(body)).id
      await labApi.updateStrategy(id, body)
      return id
    },
    onSuccess: (id) => {
      qc.invalidateQueries({ queryKey: ['lab', 'strategies'] })
      qc.invalidateQueries({ queryKey: ['lab', 'strategy', id] })
    },
  })
}

export function useDeleteLabStrategy() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => labApi.deleteStrategy(id),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['lab', 'strategies'] }),
    onSettled: (_data, _error, id) => qc.removeQueries({ queryKey: ['lab', 'strategy', id] }),
  })
}

export function useLabParse() {
  return useMutation({ mutationFn: (text: string) => labApi.parse(text) })
}

export function useLabCheck() {
  return useMutation({ mutationFn: (spec: LabSpec) => labApi.check(spec) })
}

export function useLabCoverage(underlying: string) {
  return useQuery({
    queryKey: ['lab', 'coverage', underlying],
    queryFn: () => labApi.coverage(underlying),
    // Switching the index keeps the last answer on screen while the new one loads.
    placeholderData: keepPreviousData,
    staleTime: 5 * 60_000,
  })
}

export function useStartLabRun() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (body: LabRunBody) => labApi.startRun(body),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['lab', 'runs'] })
      qc.invalidateQueries({ queryKey: ['lab', 'strategies'] })
    },
  })
}

/** Every run, newest first; polls fast only while one waits or runs. */
export function useLabRuns() {
  return useQuery({
    queryKey: ['lab', 'runs'],
    queryFn: async () => {
      const runs = await labApi.runs()
      return Array.isArray(runs) ? [...runs].sort((a, b) => (b.createdUtc ?? '').localeCompare(a.createdUtc ?? '')) : []
    },
    refetchInterval: (query: { state: { data?: LabRunSummary[] } }) =>
      query.state.data?.some((r) => isLabRunActive(r.status)) ? RUNS_POLL_ACTIVE_MS : RUNS_POLL_IDLE_MS,
  })
}

/**
 * One run, every 2 s while it waits or runs. A run that never loaded (a
 * deleted or mistyped id) is not polled: the page shows the error.
 */
export function useLabRun(id: number | null) {
  return useQuery({
    queryKey: ['lab', 'run', id],
    queryFn: () => labApi.run(id!),
    enabled: id != null,
    refetchInterval: (query: { state: { data?: LabRun; status: string } }) => {
      const { data, status } = query.state
      if (!data) return status === 'error' ? false : LAB_RUN_POLL_MS
      return isLabRunActive(data.status) ? LAB_RUN_POLL_MS : false
    },
  })
}

export function useStopLabRun() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => labApi.stopRun(id),
    onSuccess: (_data, id) => {
      qc.invalidateQueries({ queryKey: ['lab', 'runs'] })
      qc.invalidateQueries({ queryKey: ['lab', 'run', id] })
    },
  })
}

export function useDeleteLabRun() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => labApi.deleteRun(id),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['lab', 'runs'] })
      qc.invalidateQueries({ queryKey: ['lab', 'strategies'] })
    },
    // Dropped after the caller's own onSuccess (which leaves the page), so a
    // still-mounted run page does not poll a deleted id.
    onSettled: (_data, _error, id) => qc.removeQueries({ queryKey: ['lab', 'run', id] }),
  })
}

/**
 * One trade's day on a chart; a finished run's charts never change. The desk draws it on request (a tool run), which
 * is the admin's to ask for: a view-only account passes `enabled` false.
 */
export function useLabTradeChart(runId: number | null, trade: number | null, enabled = true) {
  return useQuery({
    queryKey: ['lab', 'chart', runId, trade],
    queryFn: () => labApi.tradeChart(runId!, trade!),
    enabled: enabled && runId != null && trade != null,
    staleTime: Number.POSITIVE_INFINITY,
    retry: 1,
  })
}
