"use client";

import { useEffect, useState } from "react";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import {
  HubConnection,
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
} from "@microsoft/signalr";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { API_URL } from "@/lib/api";
import { cn } from "@/lib/utils";
import type {
  MonitorStatus,
  MonitorStatusChangedPayload,
} from "@/lib/types";
import { MonitorStatusPill } from "./MonitorStatusPill";
import { usePeriodicRefresh } from "./usePeriodicRefresh";

interface Props {
  monitorId: string;
  status: MonitorStatus;
  lastCheckedAt: string | null;
  staleAfterSec: number;
  staleInSec: number | null;
  isEnabled: boolean;
}

export default function MonitorDetailLive({
  monitorId,
  status: polledStatus,
  lastCheckedAt: polledCheckedAt,
  staleAfterSec,
  staleInSec,
  isEnabled,
}: Props) {
  const router = useRouter();
  const t = useTranslations("pages.monitors_detail.live");
  usePeriodicRefresh();
  const [lastEvent, setLastEvent] =
    useState<MonitorStatusChangedPayload | null>(null);
  const [connected, setConnected] = useState(false);

  useEffect(() => {
    let cancelled = false;
    const connection: HubConnection = new HubConnectionBuilder()
      .withUrl(`${API_URL}/hubs/dashboard`, { withCredentials: true })
      .withAutomaticReconnect()
      .configureLogging(LogLevel.Warning)
      .build();

    connection.on(
      "MonitorStatusChanged",
      (payload: MonitorStatusChangedPayload) => {
        if (cancelled) return;
        if (payload.monitorId !== monitorId) return;
        setLastEvent(payload);
        router.refresh();
      },
    );

    connection.onreconnected(() => {
      setConnected(true);
      connection.invoke("JoinMonitor", monitorId).catch(() => {});
    });
    connection.onclose(() => setConnected(false));

    connection
      .start()
      .then(async () => {
        if (cancelled) return;
        setConnected(true);
        try {
          await connection.invoke("JoinMonitor", monitorId);
        } catch {
          // Si el hub no implementa JoinMonitor todavía
        }
      })
      .catch(() => {
        if (!cancelled) setConnected(false);
      });

    return () => {
      cancelled = true;
      if (connection.state === HubConnectionState.Connected) {
        connection.invoke("LeaveMonitor", monitorId).catch(() => {});
      }
      connection.stop().catch(() => {});
    };
  }, [monitorId, router]);

  // The event wins only until a refresh brings something at least as recent.
  const live =
    lastEvent !== null &&
    (polledCheckedAt === null ||
      Date.parse(lastEvent.timestamp) > Date.parse(polledCheckedAt))
      ? lastEvent
      : null;
  const status = live?.to ?? polledStatus;
  const lastCheckedAt = live?.timestamp ?? polledCheckedAt;
  const observation = {
    lastCheckedAt,
    staleInSec: live ? staleAfterSec : staleInSec,
  };
  const lastLatency = lastEvent?.latencyMs ?? null;

  return (
    <Card>
      <CardHeader className="flex-row items-center justify-between space-y-0 pb-3">
        <CardTitle className="text-sm font-medium uppercase tracking-wider text-muted-foreground">
          {t("title")}
        </CardTitle>
        <span
          className={cn(
            "inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-[11px] font-medium",
            connected
              ? "border-success/30 bg-success/10 text-success-foreground"
              : "border-border bg-muted text-muted-foreground",
          )}
        >
          <span
            className={cn(
              "size-1.5 rounded-full",
              connected ? "bg-success" : "bg-muted-foreground",
            )}
          />
          {connected ? t("hub_connected") : t("hub_disconnected")}
        </span>
      </CardHeader>
      <CardContent>
        <div className="flex items-center gap-3">
          <MonitorStatusPill
            status={status}
            disabled={!isEnabled}
            observation={observation}
          />
          {lastLatency !== null ? (
            <span className="font-mono text-xs text-foreground">
              {t("last_latency", { ms: lastLatency })}
            </span>
          ) : null}
        </div>
        <div className="mt-2 text-xs text-muted-foreground">
          {lastCheckedAt
            ? t("last_check", { when: new Date(lastCheckedAt).toLocaleString() })
            : t("never_checked")}
        </div>
      </CardContent>
    </Card>
  );
}
