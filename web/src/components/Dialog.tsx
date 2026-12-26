import { useLayoutEffect, useRef, type ReactNode } from "react";

// Native modality keeps the host controls and global navigation out of the tab order.
export function Dialog({ titleId, onDismiss, children }: {
  titleId: string;
  onDismiss: (() => void) | null;
  children: ReactNode;
}) {
  const ref = useRef<HTMLDialogElement>(null);
  useLayoutEffect(() => {
    const element = ref.current!;
    element.showModal();
    return () => element.close();
  }, []);
  return (
    <dialog
      ref={ref}
      aria-labelledby={titleId}
      aria-modal="true"
      className="m-auto max-w-[calc(100vw-2rem)] w-[620px] bg-transparent text-inherit overflow-visible backdrop:bg-black/60 backdrop:backdrop-blur-sm"
      onCancel={event => {
        event.preventDefault();
        onDismiss?.();
      }}
    >
      {children}
    </dialog>
  );
}
